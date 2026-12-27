using System.Text;

namespace Flora.Search;

public enum CandidateKind { Session = 0, Memory = 1, Todo = 2 }

public sealed record HybridSearchOptions
{
    public int Limit { get; init; } = 10;
    public int RrfK { get; init; } = 60;
    public bool IncludeUserNotes { get; init; } = false;
    public bool IncludeCustomer { get; init; } = false;
    public bool IncludeTranslations { get; init; } = false;
    public bool UseSemanticEmbeddings { get; init; } = true;
    public int MaxSemanticCandidates { get; init; } = 256;
    public double MinSemanticSimilarity { get; init; } = 0.15;
    public string? GroupIdFilter { get; init; }
    public Func<string, string?>? SessionGroupLookup { get; init; }
    public SpeakerDisplayMode SpeakerDisplay { get; init; } = SpeakerDisplayMode.Name;
}

public sealed record SessionSearchHit(
    string SessionId,
    double Score,
    IReadOnlyList<int> MatchedLineIndices,
    string Snippet,
    double Bm25Score = 0,
    double SemanticScore = 0,
    double? BestSeconds = null,
    string? Title = null);

public sealed record RetrievalCandidate(
    string Id,
    CandidateKind Kind,
    string Title,
    string Text,
    double Score,
    string? SessionId = null,
    string? GroupId = null,
    DateTime? TimestampUtc = null,
    MemoryKind? MemoryKind = null,
    string? Owner = null,
    string? Due = null,
    IReadOnlyList<int>? MatchedLineIndices = null);

public sealed record SearchCandidatesRequest(
    string Query,
    IReadOnlyList<Session> Sessions,
    IReadOnlySet<string>? AllowedSessionIds,
    IReadOnlyList<ProjectNote>? Memories = null,
    IReadOnlySet<string>? AllowedGroupIds = null,
    IReadOnlyList<TodoEntry>? Todos = null,
    HybridSearchOptions? Options = null);

/// Pure managed C# BM25 + RRF (k=60) hybrid search engine with incremental session caching
/// and strict fail-closed scope isolation. Zero native dependencies (no SQLite, no ONNX).
public sealed class HybridSearchEngine(ILocalEmbeddingProvider? embeddingProvider = null)
{
    private const double Bm25K1 = 1.2;
    private const double Bm25B = 0.75;

    private readonly object indexGate = new();
    private readonly Dictionary<string, int> vocab = new(StringComparer.Ordinal);
    private readonly Dictionary<int, List<Posting>> postings = [];
    private readonly List<SessionDocEntry?> slots = [];
    private readonly Dictionary<string, SessionDocEntry> bySessionId = new(StringComparer.Ordinal);
    private readonly Queue<int> freeSlots = new();

    private readonly record struct Posting(int DocSlot, int Tf);
    private readonly record struct TermCount(int TermId, int Tf);

    private sealed class SessionDocEntry
    {
        public required string SessionId { get; init; }
        public required int DocSlot { get; init; }
        public required long EditVersion { get; init; }
        public required long NotesVersion { get; init; }
        public required int LineCount { get; init; }
        public required bool IncludeUserNotes { get; init; }
        public required bool IncludeTranslations { get; init; }
        public required SpeakerDisplayMode SpeakerDisplay { get; init; }
        public required string DisplayTitle { get; init; }
        public required DateTime StartedAtUtc { get; init; }
        public required string SummaryForEmbedding { get; init; }
        public required string ContentHash { get; init; }
        public required int TokenLength { get; init; }
        public required int[] TitleTermIds { get; init; }
        public required TermCount[] TermCounts { get; init; }
        public required Session SessionRef { get; init; }
    }

    public IReadOnlyList<SessionSearchHit> SearchAuthorizedSessionsBm25(
        string query,
        IReadOnlyList<Session> sessions,
        IReadOnlySet<string>? allowedSessionIds,
        HybridSearchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        options ??= new HybridSearchOptions();
        if (string.IsNullOrWhiteSpace(query) || allowedSessionIds == null || allowedSessionIds.Count == 0 || options.Limit <= 0)
            return [];

        var queryTerms = TokenizeUnique(query);
        if (queryTerms.Count == 0) return [];

        SessionDocEntry[] authorizedDocs;
        double[] bm25Scores;
        lock (indexGate)
        {
            SyncSessionsLocked(sessions, options);
            authorizedDocs = CollectAuthorizedDocsLocked(sessions, allowedSessionIds, options);
            if (authorizedDocs.Length == 0) return [];
            bm25Scores = ScoreBm25Locked(authorizedDocs, queryTerms);
        }

        return BuildSessionHitsFromScores(authorizedDocs, bm25Scores, null, queryTerms, options);
    }

    public async Task<IReadOnlyList<SessionSearchHit>> SearchAuthorizedSessionsAsync(
        string query,
        IReadOnlyList<Session> sessions,
        IReadOnlySet<string>? allowedSessionIds,
        HybridSearchOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        options ??= new HybridSearchOptions();
        if (string.IsNullOrWhiteSpace(query) || allowedSessionIds == null || allowedSessionIds.Count == 0 || options.Limit <= 0)
            return [];

        var queryTerms = TokenizeUnique(query);
        var queryVec = await TryEmbedQueryAsync(query, options, ct).ConfigureAwait(false);
        if (queryTerms.Count == 0 && queryVec == null) return [];

        return await SearchAuthorizedSessionsCoreAsync(sessions, allowedSessionIds, queryTerms, queryVec, options, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RetrievalCandidate>> SearchCandidatesAsync(
        SearchCandidatesRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var options = request.Options ?? new HybridSearchOptions();
        if (string.IsNullOrWhiteSpace(request.Query) || options.Limit <= 0)
            return [];

        var queryTerms = TokenizeUnique(request.Query);
        var queryVec = await TryEmbedQueryAsync(request.Query, options, ct).ConfigureAwait(false);
        if (queryTerms.Count == 0 && queryVec == null)
            return [];

        var results = new List<RetrievalCandidate>();
        if (request.AllowedSessionIds is { Count: > 0 } && request.Sessions.Count > 0)
        {
            var sessionHits = await SearchAuthorizedSessionsCoreAsync(
                request.Sessions, request.AllowedSessionIds, queryTerms, queryVec, options, ct).ConfigureAwait(false);
            foreach (var hit in sessionHits)
            {
                results.Add(new RetrievalCandidate(
                    hit.SessionId, CandidateKind.Session, hit.Title ?? hit.SessionId, hit.Snippet, hit.Score,
                    SessionId: hit.SessionId, GroupId: options.SessionGroupLookup?.Invoke(hit.SessionId),
                    MatchedLineIndices: hit.MatchedLineIndices));
            }
        }

        if (request.Memories is { Count: > 0 } && request.AllowedGroupIds is { Count: > 0 })
            results.AddRange(await SearchMemoriesAsync(request.Memories, request.AllowedGroupIds, queryTerms, queryVec, options, ct).ConfigureAwait(false));

        if (request.Todos is { Count: > 0 } && (request.AllowedSessionIds is { Count: > 0 } || request.AllowedGroupIds is { Count: > 0 }))
            results.AddRange(await SearchTodosAsync(request.Todos, request.AllowedSessionIds, request.AllowedGroupIds, queryTerms, queryVec, options, ct).ConfigureAwait(false));

        return results.OrderByDescending(c => c.Score).ThenByDescending(c => c.TimestampUtc ?? DateTime.MinValue).Take(options.Limit).ToList();
    }

    private async Task<float[]?> TryEmbedQueryAsync(string query, HybridSearchOptions options, CancellationToken ct)
    {
        if (!options.UseSemanticEmbeddings || embeddingProvider is not { IsEnabled: true }) return null;
        return LocalEmbeddingClient.NormalizeVector(await embeddingProvider.EmbedQueryAsync(query, ct).ConfigureAwait(false));
    }

    private async Task<IReadOnlyList<SessionSearchHit>> SearchAuthorizedSessionsCoreAsync(
        IReadOnlyList<Session> sessions,
        IReadOnlySet<string> allowedSessionIds,
        IReadOnlyList<string> queryTerms,
        float[]? queryVec,
        HybridSearchOptions options,
        CancellationToken ct)
    {
        SessionDocEntry[] authorizedDocs;
        double[] bm25Scores;
        lock (indexGate)
        {
            SyncSessionsLocked(sessions, options);
            authorizedDocs = CollectAuthorizedDocsLocked(sessions, allowedSessionIds, options);
            if (authorizedDocs.Length == 0) return [];
            bm25Scores = queryTerms.Count > 0 ? ScoreBm25Locked(authorizedDocs, queryTerms) : new double[authorizedDocs.Length];
        }

        double[]? semanticScores = queryVec != null
            ? await ScoreSessionsSemanticAsync(authorizedDocs, bm25Scores, queryVec, options, ct).ConfigureAwait(false)
            : null;
        return BuildSessionHitsFromScores(authorizedDocs, bm25Scores, semanticScores, queryTerms, options);
    }

    private async Task<List<RetrievalCandidate>> SearchMemoriesAsync(
        IReadOnlyList<ProjectNote> memories,
        IReadOnlySet<string> allowedGroupIds,
        IReadOnlyList<string> queryTerms,
        float[]? queryVec,
        HybridSearchOptions options,
        CancellationToken ct)
    {
        var authorized = new List<(ProjectNote Note, string SearchText)>();
        for (var i = 0; i < memories.Count; i++)
        {
            var m = memories[i];
            if (!allowedGroupIds.Contains(m.GroupId)) continue;
            if (!string.IsNullOrWhiteSpace(options.GroupIdFilter) && !string.Equals(m.GroupId, options.GroupIdFilter, StringComparison.Ordinal))
                continue;
            var text = options.IncludeCustomer && !string.IsNullOrWhiteSpace(m.Customer)
                ? $"{m.Text} {m.Source} {m.Customer}"
                : string.IsNullOrWhiteSpace(m.Source) ? m.Text : $"{m.Text} {m.Source}";
            authorized.Add((m, text));
        }
        if (authorized.Count == 0) return [];

        var bm25 = ScoreAdHocBm25(authorized.Select(x => x.SearchText).ToList(), queryTerms);
        double[]? sem = queryVec != null && embeddingProvider is { IsEnabled: true }
            ? await ComputeSemanticArrayAsync(authorized.Select(x => ($"mem:{x.Note.Id}", LocalEmbeddingClient.ComputeContentHash(x.SearchText), x.SearchText)).ToList(), queryVec, ct).ConfigureAwait(false)
            : null;

        var fused = FuseRrf(authorized.Count, bm25, sem, options.RrfK, options.MinSemanticSimilarity);
        var limit = Math.Min(options.Limit, fused.Count);
        var list = new List<RetrievalCandidate>(limit);
        for (var i = 0; i < limit; i++)
        {
            var note = authorized[fused[i].Index].Note;
            list.Add(new RetrievalCandidate(note.Id, CandidateKind.Memory, note.Kind.ToString(), note.Text, fused[i].Score,
                GroupId: note.GroupId, TimestampUtc: note.UpdatedUtc, MemoryKind: note.Kind));
        }
        return list;
    }

    private async Task<List<RetrievalCandidate>> SearchTodosAsync(
        IReadOnlyList<TodoEntry> todos,
        IReadOnlySet<string>? allowedSessionIds,
        IReadOnlySet<string>? allowedGroupIds,
        IReadOnlyList<string> queryTerms,
        float[]? queryVec,
        HybridSearchOptions options,
        CancellationToken ct)
    {
        var authorized = new List<(TodoEntry Todo, string SearchText)>();
        for (var i = 0; i < todos.Count; i++)
        {
            var t = todos[i];
            var isAllowed = !string.IsNullOrEmpty(t.SessionId)
                ? allowedSessionIds != null && allowedSessionIds.Contains(t.SessionId)
                : !string.IsNullOrEmpty(t.GroupId) && allowedGroupIds != null && allowedGroupIds.Contains(t.GroupId);
            if (!isAllowed) continue;
            if (!string.IsNullOrWhiteSpace(options.GroupIdFilter) && !string.Equals(t.GroupId, options.GroupIdFilter, StringComparison.Ordinal))
                continue;

            var sb = new StringBuilder(t.Text.Length + 64).Append(t.Text);
            if (!string.IsNullOrWhiteSpace(t.Owner)) sb.Append(' ').Append(t.Owner);
            if (!string.IsNullOrWhiteSpace(t.Due)) sb.Append(' ').Append(t.Due);
            if (!string.IsNullOrWhiteSpace(t.SessionTitle)) sb.Append(' ').Append(t.SessionTitle);
            authorized.Add((t, sb.ToString()));
        }
        if (authorized.Count == 0) return [];

        var bm25 = ScoreAdHocBm25(authorized.Select(x => x.SearchText).ToList(), queryTerms);
        double[]? sem = queryVec != null && embeddingProvider is { IsEnabled: true }
            ? await ComputeSemanticArrayAsync(authorized.Select((x, idx) => ($"todo:{x.Todo.SessionId}:{idx}", LocalEmbeddingClient.ComputeContentHash(x.SearchText), x.SearchText)).ToList(), queryVec, ct).ConfigureAwait(false)
            : null;

        var fused = FuseRrf(authorized.Count, bm25, sem, options.RrfK, options.MinSemanticSimilarity);
        var limit = Math.Min(options.Limit, fused.Count);
        var list = new List<RetrievalCandidate>(limit);
        for (var i = 0; i < limit; i++)
        {
            var todo = authorized[fused[i].Index].Todo;
            list.Add(new RetrievalCandidate(
                todo.LinkedActionId ?? $"{todo.SessionId}:{todo.Text}", CandidateKind.Todo, todo.SessionTitle, todo.Text, fused[i].Score,
                SessionId: string.IsNullOrEmpty(todo.SessionId) ? null : todo.SessionId,
                GroupId: todo.GroupId, TimestampUtc: todo.MeetingStartedAt.ToUniversalTime(), Owner: todo.Owner, Due: todo.Due));
        }
        return list;
    }

    private void SyncSessionsLocked(IReadOnlyList<Session> sessions, HybridSearchOptions options)
    {
        var activeIds = new HashSet<string>(sessions.Count, StringComparer.Ordinal);
        for (var i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            if (string.IsNullOrEmpty(session.Id)) continue;
            activeIds.Add(session.Id);
            if (bySessionId.TryGetValue(session.Id, out var existing) &&
                existing.EditVersion == session.EditVersion &&
                existing.NotesVersion == session.NotesVersion &&
                existing.LineCount == session.Lines.Count &&
                existing.IncludeUserNotes == options.IncludeUserNotes &&
                existing.IncludeTranslations == options.IncludeTranslations &&
                existing.SpeakerDisplay == options.SpeakerDisplay)
                continue;

            if (existing != null) RemoveDocLocked(existing);
            var slot = freeSlots.Count > 0 ? freeSlots.Dequeue() : slots.Count;
            var entry = BuildSessionEntryLocked(session, slot, options);
            if (slot == slots.Count) slots.Add(entry);
            else slots[slot] = entry;
            bySessionId[session.Id] = entry;
            AddPostingsLocked(entry);
        }

        if (bySessionId.Count > activeIds.Count)
        {
            foreach (var id in bySessionId.Keys.Where(id => !activeIds.Contains(id)).ToList())
                if (bySessionId.Remove(id, out var old)) RemoveDocLocked(old);
        }
    }

    private SessionDocEntry BuildSessionEntryLocked(Session raw, int slot, HybridSearchOptions options)
    {
        var session = options.SpeakerDisplay == SpeakerDisplayMode.NumberOnly
            ? SessionRedactor.RedactForDisplay(raw, SpeakerDisplayMode.NumberOnly)
            : raw;
        var title = session.DisplayTitle;
        var titleCounts = new Dictionary<int, int>();
        var docCounts = new Dictionary<int, int>();
        var totalTokens = 0;

        void IndexText(string? text, bool isTitle = false)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (var tok in EnumerateTokens(text))
            {
                var termId = InternTermLocked(tok);
                docCounts[termId] = docCounts.GetValueOrDefault(termId) + 1;
                if (isTitle) titleCounts[termId] = titleCounts.GetValueOrDefault(termId) + 1;
                totalTokens++;
            }
        }

        IndexText(title, isTitle: true);
        var summarySb = new StringBuilder(512).AppendLine(title);
        if (options.IncludeUserNotes && !string.IsNullOrWhiteSpace(session.UserNotes))
        {
            IndexText(session.UserNotes);
            AppendClipped(summarySb, session.UserNotes, 400);
        }

        if (session.Notes is { IsEmpty: false } n)
        {
            IndexText(n.Title);
            IndexText(n.Summary);
            AppendClipped(summarySb, n.Summary, 600);
            foreach (var t in n.Topics)
            {
                IndexText(t.Title);
                IndexText(t.Summary);
                foreach (var p in t.Points) IndexText(p);
                AppendClipped(summarySb, t.Title, 120);
            }
            foreach (var part in n.Parts())
                foreach (var item in part.Items) { IndexText(item.Text); IndexText(item.Owner); AppendClipped(summarySb, item.Text, 200); }
            foreach (var term in n.Terms) { IndexText(term.Name); IndexText(term.Note); }
        }

        for (var i = 0; i < session.Lines.Count; i++)
        {
            var line = session.Lines[i];
            IndexText(line.Src);
            if (options.IncludeTranslations && !string.IsNullOrWhiteSpace(line.Dst)) IndexText(line.Dst);
            if (summarySb.Length < 2000) AppendClipped(summarySb, line.Src, 200);
        }

        var termCounts = new TermCount[docCounts.Count];
        var idx = 0;
        foreach (var kv in docCounts) termCounts[idx++] = new TermCount(kv.Key, kv.Value);
        var summaryText = summarySb.ToString().Trim();

        return new SessionDocEntry
        {
            SessionId = raw.Id, DocSlot = slot, EditVersion = raw.EditVersion, NotesVersion = raw.NotesVersion,
            LineCount = raw.Lines.Count, IncludeUserNotes = options.IncludeUserNotes, IncludeTranslations = options.IncludeTranslations,
            SpeakerDisplay = options.SpeakerDisplay, DisplayTitle = title, StartedAtUtc = raw.StartedAt.ToUniversalTime(),
            SummaryForEmbedding = summaryText, ContentHash = LocalEmbeddingClient.ComputeContentHash(summaryText),
            TokenLength = Math.Max(1, totalTokens), TitleTermIds = titleCounts.Keys.ToArray(), TermCounts = termCounts, SessionRef = raw
        };
    }

    private static void AppendClipped(StringBuilder sb, string? text, int maxChunk)
    {
        if (string.IsNullOrWhiteSpace(text) || sb.Length >= 2400) return;
        var clean = text.Trim();
        sb.AppendLine(clean.Length > maxChunk ? clean[..maxChunk] : clean);
    }

    private int InternTermLocked(string term)
    {
        if (vocab.TryGetValue(term, out var id)) return id;
        id = vocab.Count;
        vocab[term] = id;
        return id;
    }

    private void AddPostingsLocked(SessionDocEntry entry)
    {
        foreach (var tc in entry.TermCounts)
        {
            if (!postings.TryGetValue(tc.TermId, out var list)) postings[tc.TermId] = list = [];
            list.Add(new Posting(entry.DocSlot, tc.Tf));
        }
    }

    private void RemoveDocLocked(SessionDocEntry entry)
    {
        foreach (var tc in entry.TermCounts)
        {
            if (!postings.TryGetValue(tc.TermId, out var list)) continue;
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].DocSlot != entry.DocSlot) continue;
                list[i] = list[^1];
                list.RemoveAt(list.Count - 1);
                break;
            }
        }
        slots[entry.DocSlot] = null;
        freeSlots.Enqueue(entry.DocSlot);
    }

    private SessionDocEntry[] CollectAuthorizedDocsLocked(
        IReadOnlyList<Session> sessions,
        IReadOnlySet<string> allowedSessionIds,
        HybridSearchOptions options)
    {
        var list = new List<SessionDocEntry>(Math.Min(sessions.Count, allowedSessionIds.Count));
        for (var i = 0; i < sessions.Count; i++)
        {
            var id = sessions[i].Id;
            if (string.IsNullOrEmpty(id) || !allowedSessionIds.Contains(id)) continue;
            if (!string.IsNullOrWhiteSpace(options.GroupIdFilter) && options.SessionGroupLookup != null &&
                !string.Equals(options.SessionGroupLookup(id), options.GroupIdFilter, StringComparison.Ordinal))
                continue;
            if (bySessionId.TryGetValue(id, out var entry)) list.Add(entry);
        }
        return list.ToArray();
    }

    private double[] ScoreBm25Locked(SessionDocEntry[] authorizedDocs, IReadOnlyList<string> queryTerms)
    {
        var n = authorizedDocs.Length;
        var scores = new double[n];
        var slotToAuthIdx = new int[slots.Count];
        Array.Fill(slotToAuthIdx, -1);

        long totalLen = 0;
        for (var i = 0; i < n; i++)
        {
            slotToAuthIdx[authorizedDocs[i].DocSlot] = i;
            totalLen += authorizedDocs[i].TokenLength;
        }
        var avgLen = Math.Max(1.0, (double)totalLen / n);

        foreach (var qTerm in queryTerms)
        {
            if (!vocab.TryGetValue(qTerm, out var termId) || !postings.TryGetValue(termId, out var plist) || plist.Count == 0)
                continue;

            var df = 0;
            for (var i = 0; i < plist.Count; i++)
            {
                var slot = plist[i].DocSlot;
                if ((uint)slot < (uint)slotToAuthIdx.Length && slotToAuthIdx[slot] >= 0) df++;
            }
            if (df == 0) continue;

            var idf = Math.Log(1.0 + (n - df + 0.5) / (df + 0.5));
            for (var i = 0; i < plist.Count; i++)
            {
                var p = plist[i];
                if ((uint)p.DocSlot >= (uint)slotToAuthIdx.Length) continue;
                var authIdx = slotToAuthIdx[p.DocSlot];
                if (authIdx < 0) continue;

                var doc = authorizedDocs[authIdx];
                var norm = Bm25K1 * (1.0 - Bm25B + Bm25B * (doc.TokenLength / avgLen));
                scores[authIdx] += idf * (p.Tf * (Bm25K1 + 1.0)) / (p.Tf + norm);
                if (Array.IndexOf(doc.TitleTermIds, termId) >= 0) scores[authIdx] += 0.5 * idf;
            }
        }
        return scores;
    }

    private async Task<double[]> ScoreSessionsSemanticAsync(
        SessionDocEntry[] authorizedDocs,
        double[] bm25Scores,
        float[] queryVec,
        HybridSearchOptions options,
        CancellationToken ct)
    {
        var semanticScores = new double[authorizedDocs.Length];
        if (embeddingProvider is not { IsEnabled: true } || authorizedDocs.Length == 0) return semanticScores;

        var maxCand = Math.Clamp(options.MaxSemanticCandidates, 1, 1024);
        var selectedIndices = new List<int>(Math.Min(maxCand, authorizedDocs.Length));
        var picked = new HashSet<int>();

        foreach (var idx in Enumerable.Range(0, authorizedDocs.Length).Where(i => bm25Scores[i] > 0).OrderByDescending(i => bm25Scores[i]))
        {
            if (selectedIndices.Count >= maxCand) break;
            if (picked.Add(idx)) selectedIndices.Add(idx);
        }
        if (selectedIndices.Count < maxCand)
        {
            foreach (var idx in Enumerable.Range(0, authorizedDocs.Length).Where(i => !picked.Contains(i)).OrderByDescending(i => authorizedDocs[i].StartedAtUtc))
            {
                if (selectedIndices.Count >= maxCand) break;
                selectedIndices.Add(idx);
            }
        }

        IReadOnlyList<float[]?> docVecs = embeddingProvider is LocalEmbeddingClient client
            ? await client.GetOrComputeBatchAsync(selectedIndices.Select(i => (authorizedDocs[i].SessionId, authorizedDocs[i].ContentHash, authorizedDocs[i].SummaryForEmbedding)).ToList(), ct).ConfigureAwait(false)
            : await embeddingProvider.EmbedBatchAsync(selectedIndices.Select(i => authorizedDocs[i].SummaryForEmbedding).ToList(), ct).ConfigureAwait(false);

        for (var i = 0; i < selectedIndices.Count && i < docVecs.Count; i++)
        {
            var normDoc = LocalEmbeddingClient.NormalizeVector(docVecs[i]);
            if (normDoc == null) continue;
            var sim = LocalEmbeddingClient.DotProduct(queryVec, normDoc);
            if (sim > 0) semanticScores[selectedIndices[i]] = sim;
        }
        return semanticScores;
    }

    private static List<SessionSearchHit> BuildSessionHitsFromScores(
        SessionDocEntry[] authorizedDocs,
        double[] bm25Scores,
        double[]? semanticScores,
        IReadOnlyList<string> queryTerms,
        HybridSearchOptions options)
    {
        var fused = FuseRrf(authorizedDocs.Length, bm25Scores, semanticScores, options.RrfK, options.MinSemanticSimilarity,
            (a, b) => authorizedDocs[b].StartedAtUtc.CompareTo(authorizedDocs[a].StartedAtUtc));
        var take = Math.Min(options.Limit, fused.Count);
        var hits = new List<SessionSearchHit>(take);
        for (var i = 0; i < take; i++)
        {
            var idx = fused[i].Index;
            hits.Add(BuildSessionHit(
                authorizedDocs[idx], fused[i].Score, bm25Scores[idx], semanticScores?[idx] ?? 0, queryTerms, options));
        }
        return hits;
    }

    private static SessionSearchHit BuildSessionHit(
        SessionDocEntry doc, double score, double bm25Score, double semanticScore,
        IReadOnlyList<string> queryTerms, HybridSearchOptions options)
    {
        var session = options.SpeakerDisplay == SpeakerDisplayMode.NumberOnly
            ? SessionRedactor.RedactForDisplay(doc.SessionRef, SpeakerDisplayMode.NumberOnly)
            : doc.SessionRef;

        var matchedLines = new List<(int Index, int Hits, double T, string Text)>();
        for (var i = 0; i < session.Lines.Count; i++)
        {
            var line = session.Lines[i];
            var lineText = options.IncludeTranslations && !string.IsNullOrWhiteSpace(line.Dst) ? $"{line.Src} ({line.Dst})" : line.Src;
            if (string.IsNullOrWhiteSpace(lineText)) continue;
            var hitCount = CountTermHits(lineText, queryTerms);
            if (hitCount > 0) matchedLines.Add((i, hitCount, line.T, lineText));
        }

        matchedLines.Sort((a, b) => { var cmp = b.Hits.CompareTo(a.Hits); return cmp != 0 ? cmp : a.Index.CompareTo(b.Index); });
        var lineIndices = matchedLines.Take(10).Select(m => m.Index).ToArray();
        double? bestSeconds = matchedLines.Count > 0 ? matchedLines[0].T : null;
        string? bestSnippet = matchedLines.Count > 0 ? matchedLines[0].Text : null;

        if (bestSnippet == null && options.IncludeUserNotes && !string.IsNullOrWhiteSpace(session.UserNotes))
            bestSnippet = session.UserNotes.Trim();
        if (bestSnippet == null && session.Notes is { IsEmpty: false } notes)
            bestSnippet = FindBestNoteSnippet(notes, queryTerms) ?? notes.Summary;
        if (string.IsNullOrWhiteSpace(bestSnippet))
            bestSnippet = !string.IsNullOrWhiteSpace(doc.SummaryForEmbedding) ? doc.SummaryForEmbedding : doc.DisplayTitle;

        var focusTerm = queryTerms.Count > 0 ? queryTerms[0] : "";
        return new SessionSearchHit(
            doc.SessionId, score, lineIndices, Evidence.Excerpt(bestSnippet, focusTerm, 240),
            bm25Score, semanticScore, bestSeconds, doc.DisplayTitle);
    }

    private static string? FindBestNoteSnippet(MeetingNotes notes, IReadOnlyList<string> queryTerms)
    {
        var bestScore = 0;
        string? best = null;
        void Consider(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            var s = CountTermHits(candidate, queryTerms);
            if (s > bestScore) { bestScore = s; best = candidate; }
        }

        Consider(notes.Summary);
        foreach (var t in notes.Topics) { Consider(t.Summary); foreach (var p in t.Points) Consider(p); }
        foreach (var part in notes.Parts()) foreach (var item in part.Items) Consider(item.Text);
        return best;
    }

    private async Task<double[]?> ComputeSemanticArrayAsync(
        List<(string DocId, string ContentHash, string Text)> items, float[] queryVec, CancellationToken ct)
    {
        if (embeddingProvider is not { IsEnabled: true } || items.Count == 0) return null;
        IReadOnlyList<float[]?> vecs = embeddingProvider is LocalEmbeddingClient client
            ? await client.GetOrComputeBatchAsync(items, ct).ConfigureAwait(false)
            : await embeddingProvider.EmbedBatchAsync(items.Select(x => x.Text).ToList(), ct).ConfigureAwait(false);

        var scores = new double[items.Count];
        for (var i = 0; i < items.Count && i < vecs.Count; i++)
        {
            var norm = LocalEmbeddingClient.NormalizeVector(vecs[i]);
            if (norm == null) continue;
            var sim = LocalEmbeddingClient.DotProduct(queryVec, norm);
            if (sim > 0) scores[i] = sim;
        }
        return scores;
    }

    private static double[] ScoreAdHocBm25(IReadOnlyList<string> docs, IReadOnlyList<string> queryTerms)
    {
        var scores = new double[docs.Count];
        if (docs.Count == 0 || queryTerms.Count == 0) return scores;

        var tokenized = new Dictionary<string, int>[docs.Count];
        var docLens = new int[docs.Count];
        long totalLen = 0;
        for (var i = 0; i < docs.Count; i++)
        {
            var map = new Dictionary<string, int>(StringComparer.Ordinal);
            var len = 0;
            foreach (var tok in EnumerateTokens(docs[i])) { map[tok] = map.GetValueOrDefault(tok) + 1; len++; }
            tokenized[i] = map;
            docLens[i] = Math.Max(1, len);
            totalLen += docLens[i];
        }
        var avgLen = Math.Max(1.0, (double)totalLen / docs.Count);

        foreach (var q in queryTerms)
        {
            var df = 0;
            for (var i = 0; i < docs.Count; i++) if (tokenized[i].ContainsKey(q)) df++;
            if (df == 0) continue;

            var idf = Math.Log(1.0 + (docs.Count - df + 0.5) / (df + 0.5));
            for (var i = 0; i < docs.Count; i++)
            {
                if (!tokenized[i].TryGetValue(q, out var tf)) continue;
                var norm = Bm25K1 * (1.0 - Bm25B + Bm25B * (docLens[i] / avgLen));
                scores[i] += idf * (tf * (Bm25K1 + 1.0)) / (tf + norm);
            }
        }
        return scores;
    }

    private static int[] AssignCompetitionRanks(
        int count, double[] scores, double minScore, bool strictGreater, Func<int, int, int>? tieBreaker)
    {
        var ranked = new List<int>();
        for (var i = 0; i < count; i++)
            if (strictGreater ? scores[i] > minScore : scores[i] >= minScore) ranked.Add(i);

        ranked.Sort((a, b) =>
        {
            var cmp = scores[b].CompareTo(scores[a]);
            if (cmp != 0 && Math.Abs(scores[a] - scores[b]) >= 1e-12) return cmp;
            return tieBreaker != null ? tieBreaker(a, b) : a.CompareTo(b);
        });

        var ranks = new int[count];
        for (var r = 0; r < ranked.Count; r++)
        {
            var idx = ranked[r];
            ranks[idx] = r > 0 && Math.Abs(scores[ranked[r - 1]] - scores[idx]) < 1e-12
                ? ranks[ranked[r - 1]]
                : r + 1;
        }
        return ranks;
    }

    private static List<(int Index, double Score)> FuseRrf(
        int count, double[] bm25, double[]? semantic, int rrfK, double minSem, Func<int, int, int>? tieBreaker = null)
    {
        var bm25Rank = AssignCompetitionRanks(count, bm25, 0.0, strictGreater: true, tieBreaker);
        var semRank = semantic != null
            ? AssignCompetitionRanks(count, semantic, minSem, strictGreater: false, tieBreaker)
            : new int[count];

        var k = Math.Max(1, rrfK);
        var fused = new List<(int Index, double Score)>();
        for (var i = 0; i < count; i++)
        {
            if (bm25Rank[i] == 0 && semRank[i] == 0) continue;
            var s = (bm25Rank[i] > 0 ? 1.0 / (k + bm25Rank[i]) : 0.0) + (semRank[i] > 0 ? 1.0 / (k + semRank[i]) : 0.0);
            fused.Add((i, s));
        }
        fused.Sort((a, b) =>
        {
            var cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0 && Math.Abs(a.Score - b.Score) >= 1e-12) return cmp;
            cmp = bm25[b.Index].CompareTo(bm25[a.Index]);
            if (cmp != 0 && Math.Abs(bm25[a.Index] - bm25[b.Index]) >= 1e-12) return cmp;
            return tieBreaker != null ? tieBreaker(a.Index, b.Index) : a.Index.CompareTo(b.Index);
        });
        return fused;
    }

    private static int CountTermHits(string text, IReadOnlyList<string> queryTerms)
    {
        if (string.IsNullOrWhiteSpace(text) || queryTerms.Count == 0) return 0;
        var tokens = new HashSet<string>(EnumerateTokens(text), StringComparer.Ordinal);
        var hits = 0;
        for (var i = 0; i < queryTerms.Count; i++)
            if (tokens.Contains(queryTerms[i])) hits++;
        return hits;
    }

    internal static List<string> TokenizeUnique(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tok in EnumerateTokens(text))
        {
            if (seen.Add(tok)) list.Add(tok);
            if (list.Count >= 64) break;
        }
        return list;
    }

    internal static IEnumerable<string> EnumerateTokens(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) yield break;
        var text = HeardText.ToSimplified(raw);
        var len = text.Length;
        var i = 0;

        while (i < len)
        {
            var c = text[i];
            if (IsCjkChar(c))
            {
                var start = i;
                while (i < len && IsCjkChar(text[i])) i++;
                if (i - start == 1) yield return text.Substring(start, 1);
                else for (var j = start; j + 1 < i; j++) yield return text.Substring(j, 2);
            }
            else if (IsAsciiAlnum(c))
            {
                var start = i;
                while (i < len && (IsAsciiAlnum(text[i]) || text[i] is '_' or '-' or '.')) i++;
                var end = i;
                while (end > start && text[end - 1] is '_' or '-' or '.') end--;
                if (end <= start) continue;
                var whole = text.Substring(start, end - start).ToLowerInvariant();
                yield return whole;
                if (whole.IndexOfAny(['_', '-', '.']) < 0) continue;
                var subStart = 0;
                for (var k = 0; k <= whole.Length; k++)
                {
                    if (k != whole.Length && whole[k] is not ('_' or '-' or '.')) continue;
                    if (k > subStart)
                    {
                        var sub = whole.Substring(subStart, k - subStart);
                        if (sub != whole) yield return sub;
                    }
                    subStart = k + 1;
                }
            }
            else i++;
        }
    }

    private static bool IsCjkChar(char c) =>
        c is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF')
            or (>= '\uF900' and <= '\uFAFF') or (>= '\u3040' and <= '\u30FF') or (>= '\uAC00' and <= '\uD7AF');

    private static bool IsAsciiAlnum(char c) =>
        (uint)(c - 'A') <= ('Z' - 'A') || (uint)(c - 'a') <= ('z' - 'a') || (uint)(c - '0') <= ('9' - '0');
}
