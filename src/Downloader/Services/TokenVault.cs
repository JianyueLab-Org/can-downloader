using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Downloader.Services;

/// <summary>
/// macOS / Linux 上保存 refresh 令牌的地方（Windows 用 DPAPI，见 <see cref="AccountStore"/>）：
/// macOS 的钥匙串、Linux 的 Secret Service（GNOME 密钥环、KWallet），都用系统自带的命令访问，令牌只经过标准输入输出，不出现在命令行参数里。
/// 密钥环不可用（没有安装 secret-tool、没有桌面会话）时放到用户目录的文件里，目录 700、文件 600。
/// 不放程序目录：程序目录可以整个复制给别人。
/// </summary>
public static class TokenVault
{
    private const string Service = "CAN Downloader";
    /// <summary>密钥环可能弹出解锁窗口等用户输入，不能一直等。</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>密钥环不可用时存放令牌的目录，始终在用户目录里。</summary>
    public static string FallbackDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
        "CAN Downloader", "credentials");

    /// <summary>保存令牌，返回之后读取用的编号；都保存不了时返回 null。每次用新编号，不会读到以前的令牌。</summary>
    public static string? Store(string token)
    {
        var id = Guid.NewGuid().ToString("N");
        // Base64 里没有引号、空格，可以安全地放进 security 的命令里
        var secret = Convert.ToBase64String(Encoding.UTF8.GetBytes(token));
        if (OperatingSystem.IsMacOS())
            Run("/usr/bin/security", $"add-generic-password -U -s \"{Service}\" -a {id} -w \"{secret}\"\n", "-i");
        else
            Run("secret-tool", secret, "store", "--label=" + Service, "service", Service, "account", id);
        // security -i 的退出码不可靠，读回来确认
        if (ReadKeyring(id) == secret)
            return id;

        Log.Warn("系统密钥环不可用，登录授权保存到用户目录（只有当前用户可读写）");
        DeleteKeyring(id);
        return WriteFile(id, secret) ? id : null;
    }

    public static string? Load(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _))
            return null;
        try
        {
            var secret = File.Exists(FilePath(id)) ? File.ReadAllText(FilePath(id)) : ReadKeyring(id);
            return secret is { Length: > 0 } ? Encoding.UTF8.GetString(Convert.FromBase64String(secret)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            Log.Warn($"读取登录授权失败：{ex.Message}");
            return null;
        }
    }

    public static void Delete(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _))
            return;
        try
        {
            if (File.Exists(FilePath(id)))
            {
                File.Delete(FilePath(id));
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"删除登录授权失败：{ex.Message}");
            return;
        }
        DeleteKeyring(id);
    }

    private static string FilePath(string id) => Path.Combine(FallbackDirectory, id);

    private static bool WriteFile(string id, string secret)
    {
        if (OperatingSystem.IsWindows())
            return false;
        try
        {
            const UnixFileMode directoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(FallbackDirectory, directoryMode);
            File.SetUnixFileMode(FallbackDirectory, directoryMode);
            using var file = new FileStream(FilePath(id), new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
            file.Write(Encoding.ASCII.GetBytes(secret));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"保存登录授权失败：{ex.Message}");
            return false;
        }
    }

    private static string? ReadKeyring(string id) => OperatingSystem.IsMacOS()
        ? Run("/usr/bin/security", null, "find-generic-password", "-s", Service, "-a", id, "-w")
        : Run("secret-tool", null, "lookup", "service", Service, "account", id);

    private static void DeleteKeyring(string id)
    {
        if (OperatingSystem.IsMacOS())
            Run("/usr/bin/security", null, "delete-generic-password", "-s", Service, "-a", id);
        else
            Run("secret-tool", null, "clear", "service", Service, "account", id);
    }

    /// <summary>运行命令并返回标准输出；没有这个命令、失败或超时返回 null。不记录输入输出（里面有令牌）。</summary>
    private static string? Run(string command, string? input, params string[] arguments)
    {
        var info = new ProcessStartInfo(command, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        try
        {
            using var process = Process.Start(info);
            if (process is null)
                return null;
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            try
            {
                if (input is not null)
                    process.StandardInput.Write(input);
                process.StandardInput.Close();
            }
            catch (IOException) { /* 命令没有读输入就退出了，看退出码 */ }
            if (!process.WaitForExit(Timeout))
            {
                process.Kill(entireProcessTree: true);
                Log.Warn($"{Path.GetFileName(command)} 没有响应");
                return null;
            }
            return process.ExitCode == 0 && output.Wait(Timeout) ? output.Result.Trim() : null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or AggregateException)
        {
            return null;
        }
    }
}
