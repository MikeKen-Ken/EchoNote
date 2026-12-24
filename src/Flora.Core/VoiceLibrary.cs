using System.Text.Json;

namespace Flora;

/// One enrolled colleague's voiceprint centroid (normalized embedding vector only — never raw audio).
public sealed class VoiceProfile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public float[] Embedding { get; set; } = [];
    public int Samples { get; set; } = 1;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// Cross-meeting local voiceprint library stored in %APPDATA%/Flora/voice-library.json.
/// Allows Flora to recognize recurring speakers automatically across meetings without keeping any audio.
public sealed class VoiceLibrary
{
    public const float DefaultMinSim = 0.62f;
    public const float DefaultMargin = 0.05f;

    private readonly string path;
    private readonly object gate = new();
    private List<VoiceProfile> profiles = [];
    private Exception? loadError;

    public event Action? Changed;

    public VoiceLibrary(string? filePath = null)
    {
        path = filePath ?? Path.Combine(Paths.Roaming, "voice-library.json");
        Load();
    }

    public IReadOnlyList<VoiceProfile> Profiles
    {
        get { lock (gate) return profiles.Select(Clone).ToList(); }
    }

    public int Count
    {
        get { lock (gate) return profiles.Count; }
    }

    public bool HasName(string? name)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length == 0) return false;
        lock (gate) return profiles.Any(p => string.Equals(p.Name, clean, StringComparison.CurrentCultureIgnoreCase));
    }

    /// Enrolls a normalized voiceprint embedding under `name`. If `name` already exists, merges by running average.
    public VoiceProfile? Enroll(string name, float[] embedding, bool updateExisting = true)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length == 0 || embedding == null || embedding.Length == 0) return null;
        var norm = Normalize(embedding);
        if (norm == null) return null;

        VoiceProfile result;
        lock (gate)
        {
            var next = profiles.Select(Clone).ToList();
            var existing = next.FirstOrDefault(p => string.Equals(p.Name, clean, StringComparison.CurrentCultureIgnoreCase));
            if (existing != null && !updateExisting) return null;
            if (existing != null && existing.Embedding.Length == norm.Length)
            {
                var weight = Math.Clamp(existing.Samples, 1, 10);
                var merged = new float[norm.Length];
                for (var i = 0; i < norm.Length; i++)
                    merged[i] = existing.Embedding[i] * weight + norm[i];
                existing.Embedding = Normalize(merged) ?? norm;
                existing.Samples = Math.Min(existing.Samples + 1, 100);
                existing.Name = clean;
                existing.UpdatedAt = DateTime.UtcNow;
                result = Clone(existing);
            }
            else
            {
                if (existing != null) next.Remove(existing);
                var created = new VoiceProfile
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    Name = clean,
                    Embedding = norm,
                    Samples = 1,
                    UpdatedAt = DateTime.UtcNow,
                };
                next.Add(created);
                result = Clone(created);
            }
            if (!SaveLocked(next)) return null;
        }
        Changed?.Invoke();
        return result;
    }

    public bool Rename(string id, string newName)
    {
        var clean = (newName ?? "").Trim();
        if (clean.Length == 0) return false;
        lock (gate)
        {
            var next = profiles.Select(Clone).ToList();
            var hit = next.FirstOrDefault(p => p.Id == id);
            if (hit == null) return false;
            if (next.Any(p => p.Id != id && string.Equals(p.Name, clean, StringComparison.CurrentCultureIgnoreCase))) return false;
            hit.Name = clean;
            hit.UpdatedAt = DateTime.UtcNow;
            if (!SaveLocked(next)) return false;
        }
        Changed?.Invoke();
        return true;
    }

    public bool Remove(string id)
    {
        lock (gate)
        {
            var next = profiles.Where(p => p.Id != id).ToList();
            if (next.Count == profiles.Count || !SaveLocked(next)) return false;
        }
        Changed?.Invoke();
        return true;
    }

    public List<VoiceProfile> ExportSnapshot()
    {
        lock (gate) return profiles.Select(Clone).ToList();
    }

    public void ApplySynced(IReadOnlyList<VoiceProfile> synced)
    {
        lock (gate)
        {
            var next = synced
                .Where(p => !string.IsNullOrWhiteSpace(p.Id) && !string.IsNullOrWhiteSpace(p.Name) && p.Embedding is { Length: > 0 })
                .Select(Clone)
                .ToList();
            if (!SaveLocked(next)) throw new IOException("Voice library write failed");
        }
        Changed?.Invoke();
    }

    /// Finds the best matching enrolled profile when clearly above `minSim` and ahead of the runner-up by `margin`.
    public VoiceProfile? Match(float[] embedding, float minSim = DefaultMinSim, float margin = DefaultMargin)
    {
        if (embedding == null || embedding.Length == 0) return null;
        var norm = Normalize(embedding);
        if (norm == null) return null;

        lock (gate)
        {
            if (profiles.Count == 0) return null;
            VoiceProfile? best = null;
            float bestSim = -1f, secondSim = -1f;
            foreach (var p in profiles)
            {
                if (p.Embedding.Length != norm.Length || Normalize(p.Embedding) is not { } candidate) continue;
                var sim = Dot(norm, candidate);
                if (sim > bestSim)
                {
                    secondSim = bestSim;
                    bestSim = sim;
                    best = p;
                }
                else if (sim > secondSim)
                {
                    secondSim = sim;
                }
            }
            if (best == null || bestSim < minSim) return null;
            if (profiles.Count > 1 && secondSim >= 0 && bestSim - secondSim < margin) return null;
            return Clone(best);
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(path)) return;
            var loaded = JsonSerializer.Deserialize<List<VoiceProfile>>(File.ReadAllText(path), Json.Options)
                ?? throw new JsonException("Missing voice profiles.");
            profiles = loaded.Where(p => p != null && !string.IsNullOrWhiteSpace(p.Name) && p.Embedding is { Length: > 0 }).ToList();
        }
        catch (Exception ex)
        {
            loadError = ex;
            Log.Debug($"voices: load failed ({ex.GetType().Name})");
        }
    }

    // A failed write cannot publish an enrollment or hide a profile that is still on disk.
    private bool SaveLocked(List<VoiceProfile> next)
    {
        if (loadError != null)
        {
            Log.Debug($"voices: save blocked because load failed ({loadError.GetType().Name})");
            return false;
        }
        var tmp = path + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(next, Json.Options);
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
            profiles = next;
            return true;
        }
        catch (Exception ex)
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
            Log.Debug($"voices: save failed ({ex.GetType().Name})");
            return false;
        }
    }

    public static float[]? Normalize(float[] v)
    {
        double sq = 0;
        for (var i = 0; i < v.Length; i++) sq += (double)v[i] * v[i];
        if (!double.IsFinite(sq) || sq <= 1e-12) return null;
        var inv = (float)(1.0 / Math.Sqrt(sq));
        var res = new float[v.Length];
        for (var i = 0; i < v.Length; i++) res[i] = v[i] * inv;
        return res;
    }

    private static float Dot(float[] a, float[] b)
    {
        float d = 0;
        for (var i = 0; i < a.Length; i++) d += a[i] * b[i];
        return d;
    }

    private static VoiceProfile Clone(VoiceProfile p) => new()
    {
        Id = p.Id,
        Name = p.Name,
        Embedding = (float[])p.Embedding.Clone(),
        Samples = p.Samples,
        UpdatedAt = p.UpdatedAt,
    };
}
