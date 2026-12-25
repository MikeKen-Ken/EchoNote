using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Flora.Localization;

namespace Flora.Speech;

/// Read the existing engine location, never call the exporter's installer or open its chat database.
internal sealed record QwenInstallation(string Python, string Weights)
{
    internal static QwenInstallation Discover()
    {
        var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WeChat-Chat-Export-for-LLM");
        try
        {
            return Resolve(home, Environment.GetEnvironmentVariable("WECHAT_EXPORT_GPU_DIR"));
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException
            or InvalidOperationException or InvalidDataException or ArgumentException or NotSupportedException or UriFormatException)
        {
            throw new InvalidOperationException(L.T("未找到微信的 Qwen3-ASR 1.7B GPU 环境，请检查本机安装。"));
        }
    }

    internal static QwenInstallation Resolve(string home, string? configured)
    {
        var file = Path.Combine(home, "settings.json");
        if (File.Exists(file))
        {
            using var settings = JsonDocument.Parse(File.ReadAllText(file));
            var root = settings.RootElement;
            if (root.TryGetProperty("asr_model", out var model) && !string.IsNullOrWhiteSpace(model.GetString())
                && model.GetString() != AsrModels.IdOf(AsrModel.Qwen3Import)) throw new InvalidDataException();
            if (string.IsNullOrWhiteSpace(configured) && root.TryGetProperty("gpu_engine_dir", out var dir))
                configured = dir.GetString();
        }
        string engine = string.IsNullOrWhiteSpace(configured) ? Path.Combine(home, "gpu-engine") : configured.Trim();
        if (!Path.IsPathFullyQualified(engine)
            || new Uri(Path.GetFullPath(engine)).IsUnc) throw new InvalidDataException();
        var python = Path.Combine(engine, ".venv", "Scripts", "python.exe");
        var weights = Path.Combine(engine, "models", "Qwen3-ASR-1.7B");
        if (!File.Exists(python) || !Directory.Exists(weights)) throw new FileNotFoundException();
        return new(python, weights);
    }

    // This personal build accepts only the existing installation's launcher and model revision.
    // Hashing is cancellable and never writes a verification marker into the source directory.
    private static readonly Dictionary<string, string> Pinned = new()
    {
        ["python.exe"] = "1F3B68875F4883F8F4862F5EF87B9ACCF1DFF15F41903EB4FBDD9B49443B186E",
        ["chat_template.json"] = "75A8CFCA24F00DE72D796FBFED6858FC9614EF3DABD8696684CC3BC03A9C58FF",
        ["config.json"] = "2E74A751548B8AD7D7526D29365AD8144C345D8B412B1152D25DC6698452712F",
        ["generation_config.json"] = "1DA527824D81E07118FACFF437E03F2E24A23311E3BDEB2368973FE77E5F275C",
        ["merges.txt"] = "8831E4F1A044471340F7C0A83D7BD71306A5B867E95FD870F74D0C5308A904D5",
        ["model-00001-of-00002.safetensors"] = "A4CD1F1A04D90B757DC7F7DD26254E69A013B19E80EFE590A83C6A3BDE8608D6",
        ["model-00002-of-00002.safetensors"] = "6E0B9D9E09E2E0238E7EF3CC8A484AB387E91B90F1900BEDF88BC92D7929CCFC",
        ["model.safetensors.index.json"] = "F994739FE38E5210B9E3E8CE6C6307315E2CEAC3CB630E7B7414D69DCE520F60",
        ["preprocessor_config.json"] = "45E120A4EDA2C20C5D7F2EA9354E63536BF35E27AA573FB7CDF78017B378770D",
        ["tokenizer_config.json"] = "4942D005604266809309CABC9F4E9CB89CE855D59B14681FDC0E1CC62EA26C4C",
        ["vocab.json"] = "CA10D7E9FB3ED18575DD1E277A2579C16D108E32F27439684AFA0E10B1440910",
    };

    private readonly record struct VerifiedEntry(long Length, long LastWriteTicksUtc, string Sha256);

    // Process-local cache of SHA-256 verified files keyed by normalized full path.
    // Any length, LastWriteTimeUtc, or expected-hash change forces immediate full re-hashing.
    private static readonly ConcurrentDictionary<string, VerifiedEntry> VerifyCache =
        new(StringComparer.OrdinalIgnoreCase);

    internal static void ClearVerifyCache() => VerifyCache.Clear();

    internal Task VerifyAsync(CancellationToken token) => VerifyAsync(Pinned, null, token);

    private string? InstallRoot()
    {
        var pyDir = Path.GetDirectoryName(Path.GetFullPath(Python));
        var weightsDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Weights));
        if (string.IsNullOrEmpty(pyDir)) return weightsDir;
        pyDir = Path.TrimEndingDirectorySeparator(pyDir);

        var cur = weightsDir;
        while (!string.IsNullOrEmpty(cur))
        {
            if (IsSameOrSubPath(pyDir, cur)) return cur;
            var parent = Path.GetDirectoryName(cur);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase)) break;
            cur = Path.TrimEndingDirectorySeparator(parent);
        }
        return weightsDir;
    }

    private static bool IsSameOrSubPath(string path, string root)
    {
        var cleanRoot = Path.TrimEndingDirectorySeparator(root);
        if (string.Equals(path, cleanRoot, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = cleanRoot.EndsWith(Path.DirectorySeparatorChar) ? cleanRoot : cleanRoot + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// Checks whether the leaf file or any intermediate directory up to `installRoot` is a reparse point
    /// (symlink/junction). Reparse points bypass the verification cache so full SHA-256 hashing always runs.
    internal static bool HasReparsePointOnPath(string fullFilePath, string? installRoot)
    {
        try
        {
            if ((File.GetAttributes(fullFilePath) & FileAttributes.ReparsePoint) != 0)
                return true;

            var stopAt = string.IsNullOrEmpty(installRoot)
                ? null
                : Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
            var dir = Path.GetDirectoryName(fullFilePath);
            while (!string.IsNullOrEmpty(dir))
            {
                var cleanDir = Path.TrimEndingDirectorySeparator(dir);
                if ((File.GetAttributes(cleanDir) & FileAttributes.ReparsePoint) != 0)
                    return true;
                if (stopAt != null && string.Equals(cleanDir, stopAt, StringComparison.OrdinalIgnoreCase))
                    break;
                var parent = Path.GetDirectoryName(cleanDir);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, cleanDir, StringComparison.OrdinalIgnoreCase))
                    break;
                dir = parent;
            }
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    internal async Task VerifyAsync(IReadOnlyDictionary<string, string> manifest, Action<string>? onHashed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (File.Exists(Path.Combine(Weights, "model.safetensors"))) throw new InvalidDataException();
            var installRoot = InstallRoot();
            foreach (var (name, expected) in manifest)
            {
                token.ThrowIfCancellationRequested();
                string file = name == "python.exe" ? Python : Path.Combine(Weights, name);
                string fullPath = Path.GetFullPath(file);
                var info = new FileInfo(fullPath);
                if (!info.Exists)
                {
                    VerifyCache.TryRemove(fullPath, out _);
                    throw new FileNotFoundException();
                }

                var isReparse = HasReparsePointOnPath(fullPath, installRoot);
                var length = info.Length;
                var lastWriteTicks = info.LastWriteTimeUtc.Ticks;
                if (!isReparse
                    && VerifyCache.TryGetValue(fullPath, out var cached)
                    && cached.Length == length
                    && cached.LastWriteTicksUtc == lastWriteTicks
                    && string.Equals(cached.Sha256, expected, StringComparison.Ordinal))
                {
                    continue;
                }

                await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var hash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
                var actual = Convert.ToHexString(hash);
                onHashed?.Invoke(fullPath);
                if (!string.Equals(actual, expected, StringComparison.Ordinal))
                {
                    VerifyCache.TryRemove(fullPath, out _);
                    throw new InvalidDataException();
                }

                if (!isReparse)
                {
                    info.Refresh();
                    if (info.Exists
                        && !HasReparsePointOnPath(fullPath, installRoot)
                        && info.Length == length
                        && info.LastWriteTimeUtc.Ticks == lastWriteTicks)
                    {
                        if (VerifyCache.Count >= 256) VerifyCache.Clear();
                        VerifyCache[fullPath] = new VerifiedEntry(length, lastWriteTicks, actual);
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new InvalidOperationException(L.T("本机模型或运行环境与已验证版本不符，已停止导入。"));
        }
    }
}
