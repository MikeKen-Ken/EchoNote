using System.Diagnostics;
using System.Security.Cryptography;

namespace Flora;

/// The only handoff to the independent desktop exporter is opening its normal GUI.
/// Keep the existing local path + digest association independent of the search folder.
public sealed class WeChatTool(string profile)
{
    public const string ProgramName = "WeChat-Chat-Export-for-LLM.exe";
    private readonly string association = Path.Combine(profile, "wechat-tool.txt");
    public bool Associated => File.Exists(association);

    private static string Fingerprint(string path)
    {
        if (!Path.IsPathFullyQualified(path) ||
            !Path.GetFileName(path).Equals(ProgramName, StringComparison.OrdinalIgnoreCase) ||
            new Uri(path).IsUnc || !File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException();
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    public async Task BindAsync(string path, CancellationToken token)
    {
        // Resume on the caller's dispatcher before committing. Closing the picker owner
        // revokes this selection even if a slow digest completes after a new window opens.
        var digest = await Task.Run(() => Fingerprint(path), token);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(profile);
        var temp = association + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllLines(temp, [path, digest]);
            File.Move(temp, association, true);
        }
        finally { File.Delete(temp); }
    }

    public void Unbind() => File.Delete(association);

    public ProcessStartInfo? LaunchInfo()
    {
        try
        {
            if (!Associated || File.ReadAllLines(association) is not [var path, var hash] ||
                Fingerprint(path) != hash) return null;
            return new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = false };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or UriFormatException)
        {
            return null;
        }
    }
}
