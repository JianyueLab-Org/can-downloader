using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace Downloader.Services;

/// <summary>
/// 下载器使用的目录，默认都在程序所在目录下（便携，复制整个目录即可带走）：
/// data（账号、安装记录、设置、清单缓存）、logs（按日期分文件的日志）、downloads（安装包缓存）、apps（默认安装目录）。
/// macOS 的 .app 包里不能写东西，Linux 用系统包装在 /opt 时程序目录不可写，这两种情况放到用户目录：
/// ~/Library/Application Support/CAN Downloader、$XDG_DATA_HOME（默认 ~/.local/share）/CAN Downloader。Windows 始终在程序目录。
/// </summary>
public static class AppPaths
{
    /// <summary>程序所在目录。</summary>
    public static string Program { get; } = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    /// <summary>数据目录的根，下面是 data、logs、downloads、apps。设置里的相对路径相对于它。</summary>
    public static string Base { get; } = ChooseBase();

    public static string Data => Path.Combine(Base, "data");
    public static string Logs => Path.Combine(Base, "logs");
    public static string Downloads => Path.Combine(Base, "downloads");
    public static string Apps => Path.Combine(Base, "apps");

    /// <summary>设置里填的目录：展开环境变量和 ~，相对路径按数据目录解析。</summary>
    public static string Resolve(string path)
    {
        path = Environment.ExpandEnvironmentVariables(path.Trim());
        if (!OperatingSystem.IsWindows() && (path == "~" || path.StartsWith("~/", StringComparison.Ordinal)))
            path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..];
        return Path.GetFullPath(path, Base);
    }

    /// <summary>保存用的路径：数据目录里的路径存为相对路径（整个目录搬走、复制后仍然有效），其他位置存完整路径。</summary>
    public static string ToStored(string path)
    {
        var full = Resolve(path);
        var relative = Path.GetRelativePath(Base, full);
        return relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? full : relative;
    }

    public static bool IsWritable(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".write-test-{Environment.ProcessId}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string ChooseBase()
    {
        if (OperatingSystem.IsWindows() || PlatformInfo.MacAppBundle is null && IsWritable(Program))
            return Program;
        // .NET 在 macOS 上是 ~/Library/Application Support，Linux 上是 $XDG_DATA_HOME 或 ~/.local/share
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
        var directory = Path.Combine(root, "CAN Downloader");
        Directory.CreateDirectory(directory);
        return directory;
    }
}

/// <summary>下载器在本机保存的数据：程序目录下 data 里的 JSON 文件。</summary>
public static class LocalData
{
    // 中文原样写出，方便直接查看、修改
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    public static string Root => AppPaths.Data;

    public static T? Load<T>(string name) where T : class
    {
        try
        {
            var path = Path.Combine(Root, name);
            if (!File.Exists(path))
                return null;
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(stream, Json);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 文件损坏或无法读取时当作没有
            Log.Warn($"读取 {name} 失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>先写临时文件再替换，避免写到一半时程序退出留下损坏的文件。</summary>
    public static void Save<T>(string name, T value, bool throwOnError = false)
    {
        var path = Path.Combine(Root, name);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(Root);
                File.WriteAllText(temp, JsonSerializer.Serialize(value, Json));
            }
            else
            {
                // 只让当前用户读写
                Directory.CreateDirectory(Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                using (var file = new FileStream(temp, new FileStreamOptions
                       {
                           Mode = FileMode.Create, Access = FileAccess.Write,
                           UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                       }))
                using (var writer = new StreamWriter(file))
                    writer.Write(JsonSerializer.Serialize(value, Json));
            }
            if (throwOnError)
            {
                using var durable = new FileStream(temp, FileMode.Open, FileAccess.Write, FileShare.None);
                durable.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { /* 留下的临时文件不影响 */ }
            if (throwOnError)
                throw;
            // 保存失败不影响本次使用
            Log.Warn($"保存 {name} 失败：{ex.Message}");
        }
    }
}

/// <summary>登录选项与自动登录用的 OAuth refresh 令牌。</summary>
public sealed class AccountSettings
{
    public bool AutoLogin { get; set; }

    public DateTimeOffset? RetentionExpiresAt { get; set; }

    /// <summary>refresh 令牌（每次刷新都会换新），用 DPAPI 加密，只有当前用户能解开。只在 Windows 上使用；其他平台上只会是旧版本留下的，下次保存时移走。</summary>
    public string? RefreshToken { get; set; }

    /// <summary>macOS / Linux：令牌在 <see cref="TokenVault"/> 里的编号，令牌本身不在这个文件里。</summary>
    public string? TokenId { get; set; }
}

public static class AccountStore
{
    /// <summary>联调（CAN_API_URL）时另存一份，不把线上的令牌发给别的 API，也不覆盖它。</summary>
    private static string FileName => CanApi.IsCustom ? "account.dev.json" : "account.json";
    private static readonly byte[] Entropy = "CAN-Downloader-oauth"u8.ToArray();

    public static AccountSettings Load()
    {
        var settings = LocalData.Load<AccountSettings>(FileName) ?? new AccountSettings();
        if ((settings.RefreshToken ?? settings.TokenId) is not null
            && (!settings.AutoLogin || settings.RetentionExpiresAt is null || settings.RetentionExpiresAt <= DateTimeOffset.UtcNow))
            SaveRefreshToken(settings, null);
        return settings;
    }

    public static void Save(AccountSettings settings) => LocalData.Save(FileName, settings);

    public static string? LoadRefreshToken(AccountSettings settings)
    {
        if (!OperatingSystem.IsWindows() && settings.TokenId is { } id)
            return TokenVault.Load(id);
        if (settings.RefreshToken is not { Length: > 0 } stored)
            return null;
        try
        {
            var bytes = Convert.FromBase64String(stored);
            if (OperatingSystem.IsWindows())
                bytes = ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return null;
        }
    }

    /// <summary>最近一次要保存的令牌没能保存（密钥环不可用、文件写不进去）：本次照常使用，下次启动需要重新登录。</summary>
    public static bool SaveFailed { get; private set; }

    /// <summary>保存或清除（<paramref name="refreshToken"/> 为 null）refresh 令牌，并写入文件。</summary>
    public static void SaveRefreshToken(AccountSettings settings, string? refreshToken)
    {
        var previous = settings.TokenId;
        settings.RefreshToken = null;
        settings.TokenId = null;
        if (refreshToken is not null)
        {
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    settings.RefreshToken = Convert.ToBase64String(
                        ProtectedData.Protect(Encoding.UTF8.GetBytes(refreshToken), Entropy, DataProtectionScope.CurrentUser));
                }
                catch (CryptographicException ex) { Log.Warn($"无法加密登录授权，不保存：{ex.Message}"); }
            }
            else
                settings.TokenId = TokenVault.Store(refreshToken);
        }
        settings.RetentionExpiresAt = (settings.RefreshToken ?? settings.TokenId) is null ? null : DateTimeOffset.UtcNow.AddDays(30);
        var saved = true;
        try { LocalData.Save(FileName, settings, throwOnError: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 不影响本次使用，下次启动需要重新登录
            Log.Warn($"保存 {FileName} 失败：{ex.Message}");
            saved = false;
        }
        SaveFailed = refreshToken is not null && (!saved || (settings.RefreshToken ?? settings.TokenId) is null);
        if (OperatingSystem.IsWindows())
            return;
        // 编号没有写进文件的令牌以后找不到，不留在密钥环里
        if (!saved && settings.TokenId is { } orphan)
        {
            TokenVault.Delete(orphan);
            settings.TokenId = null;
        }
        // 旧令牌已经换新作废或正在退出登录，写入失败也要删除
        if (previous is not null)
            TokenVault.Delete(previous);
    }
}

/// <summary>一个已安装的软件：版本、位置和安装的文件（卸载、更新时删除旧文件用）。</summary>
public sealed class InstallRecord
{
    public string? TransactionId { get; set; }
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    public string Path { get; set; } = "";
    /// <summary>相对安装目录的文件路径。</summary>
    public List<string> Files { get; set; } = [];
    public DateTimeOffset InstalledAt { get; set; }
}

/// <summary>
/// 本机已安装的软件，保存在 installs.json。安装目录已被手动删除的记录在读取时丢弃。
/// 数据目录里的安装位置存为相对路径（与设置一样），整个目录搬走或复制后指向新位置的软件，而不是原来那份。
/// </summary>
public static class LocalInstalls
{
    internal static readonly object Sync = new();
    private const string FileName = "installs.json";
    private static Dictionary<string, InstallRecord>? _records;

    private static Dictionary<string, InstallRecord> Records
    {
        get
        {
            if (_records is not null)
                return _records;
            InstallationTransaction.Recover();
            var loaded = LocalData.Load<List<InstallRecord>>(FileName) ?? [];
            foreach (var record in loaded.Where(r => r.Path.Length > 0))
                record.Path = AppPaths.Resolve(record.Path);
            _records = loaded
                .Where(r => r.Id.Length > 0 && Directory.Exists(r.Path))
                .GroupBy(r => r.Id)
                .ToDictionary(g => g.Key, g => g.Last());
            return _records;
        }
    }

    public static InstallRecord? Find(string id)
    {
        lock (Sync) return Records.GetValueOrDefault(id);
    }

    public static IReadOnlyList<InstallRecord> All()
    {
        lock (Sync) return Records.Values.ToList();
    }

    public static void Set(InstallRecord record)
    {
        lock (Sync)
        {
            var next = new Dictionary<string, InstallRecord>(Records) { [record.Id] = record };
            LocalData.Save(FileName, ToStored(next.Values), throwOnError: true);
            _records = next;
        }
    }

    public static void Remove(string id)
    {
        lock (Sync)
        {
            var next = new Dictionary<string, InstallRecord>(Records);
            if (!next.Remove(id)) return;
            LocalData.Save(FileName, ToStored(next.Values), throwOnError: true);
            _records = next;
        }
    }

    /// <summary>写入文件用的副本：安装位置换成 <see cref="AppPaths.ToStored"/> 的形式，内存里仍是完整路径。</summary>
    private static List<InstallRecord> ToStored(IEnumerable<InstallRecord> records) =>
        records.Select(r => new InstallRecord
        {
            TransactionId = r.TransactionId, Id = r.Id, Version = r.Version, Path = AppPaths.ToStored(r.Path),
            Files = r.Files, InstalledAt = r.InstalledAt
        }).ToList();
}
