using System.Text.Json;

namespace Flora;

public sealed partial class SessionStore
{
    // Confirm a live guess explicitly. An empty override also survives restarts and prevents
    // later model replies from bringing a rejected identity back.
    public bool TryReviewVoice(string id, int voice, string expected, bool accept) =>
        TrySaveVoiceEdit(id, updated =>
        {
            var key = voice.ToString();
            if (string.IsNullOrWhiteSpace(expected) || SpeakerLabels.NameOf(updated, voice) != expected ||
                !SpeakerLabels.VoiceNumbers(updated).ContainsKey(voice)) return false;
            if (accept && (updated.VoiceNames?.ContainsKey(key) == true ||
                SpeakerLabels.NamedAlike(updated, voice, expected) != null)) return false;
            (updated.VoiceNames ??= new())[key] = accept ? expected : "";
            updated.VoiceGuesses?.Remove(key);
            return true;
        }, allowLive: true);

    public bool TryConfirmVoice(string id, VoiceLibrary library, int voice, string candidate) =>
        TrySaveVoiceEdit(id, updated => VoiceSuggestions.Confirm(updated, library, voice, candidate));

    public bool TryDismissVoiceCandidate(string id, VoiceLibrary library, int voice, string expected) =>
        TrySaveVoiceEdit(id, updated =>
        {
            if (VoiceSuggestions.For(updated, library).GetValueOrDefault(voice) != expected) return false;
            (updated.VoiceNames ??= new())[voice.ToString()] = "";
            return true;
        });

    public bool TryResetVoiceName(string id, int voice, string expected) =>
        TrySaveVoiceEdit(id, updated =>
        {
            if (string.IsNullOrEmpty(expected) || SpeakerLabels.NameOf(updated, voice) != expected ||
                !SpeakerLabels.VoiceNumbers(updated).ContainsKey(voice)) return false;
            (updated.VoiceNames ??= new())[voice.ToString()] = "";
            return true;
        });

    public bool TryClearVoiceVectors(string id) =>
        TrySaveVoiceEdit(id, updated =>
        {
            if (updated.VoiceVectors is not { Count: > 0 }) return false;
            // Empty is an explicit deletion. Missing means a legacy or untagged session.
            updated.VoiceVectors = new();
            return true;
        });

    // Only publish after the swap. Snapshot clones both dictionaries, so failures
    // leave the old review controls and any unrelated pending edits intact.
    private bool TrySaveVoiceEdit(string id, Func<Session, bool> edit, bool allowLive = false)
    {
        lock (saveGate)
        lock (gate)
        {
            if (Get(id) is not { } current || !allowLive && (LiveId == id || current.EndedAt == null)) return false;
            var updated = Snapshot(id)!;
            if (!edit(updated)) return false;
            var path = Path.Combine(Folder(id), "session.json");
            try
            {
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(updated, Json.Options));
                if (!current.TagsUnreadable) SaveTags(Folder(id), LineTags(current));
                File.Move(path + ".tmp", path, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                Log.Debug($"store: voice edit failed ({e.GetType().Name})");
                return false;
            }
            current.VoiceNames = updated.VoiceNames;
            current.VoiceGuesses = updated.VoiceGuesses;
            current.VoiceVectors = updated.VoiceVectors;
            dirty.Remove(id);
        }
        Changed?.Invoke();
        return true;
    }
}
