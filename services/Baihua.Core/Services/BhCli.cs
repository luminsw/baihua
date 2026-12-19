using System.Diagnostics;
using System.Text;

namespace Baihua.Core.Services;

/// <summary>
/// 定位并执行 bh CLI（本地推理 / 可选容器组件的启停共用）。
/// 服务进程不一定继承用户的 PATH（LaunchAgent / systemd 环境很精简），所以不能只写死 "bh"。
/// </summary>
internal static class BhCli
{
    /// <summary>
    /// 解析 bh CLI 路径：优先 ComfyStudio:BhScript 配置，再按 BAIHUA_HOME/bin、数据目录 repo 标记、
    /// ~/.local/bin/bh、程序集向上查找 tools/bh 的顺序自动发现。
    /// </summary>
    public static string Resolve(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (Path.IsPathRooted(configured)) return configured;
            var homeCfg = Environment.GetEnvironmentVariable("BAIHUA_HOME");
            return string.IsNullOrWhiteSpace(homeCfg) ? configured : Path.Combine(homeCfg, configured);
        }

        var candidates = new List<string>();
        var scriptNames = OperatingSystem.IsWindows()
            ? new[] { "bh.ps1", "bh.cmd" }
            : new[] { "bh.sh", "bh" };
        var homeDir = Environment.GetEnvironmentVariable("BAIHUA_HOME");
        if (!string.IsNullOrWhiteSpace(homeDir))
        {
            foreach (var name in scriptNames)
            {
                candidates.Add(Path.Combine(homeDir, "bin", name));
                candidates.Add(Path.Combine(homeDir, name));
            }
            try
            {
                var marker = Path.Combine(homeDir, "config", "repo");
                if (File.Exists(marker))
                {
                    var repo = File.ReadLines(marker).FirstOrDefault()?.Trim();
                    if (!string.IsNullOrWhiteSpace(repo))
                    {
                        foreach (var name in scriptNames)
                            candidates.Add(Path.Combine(repo, "tools", "bh", name));
                    }
                }
            }
            catch
            {
                // 标记不可读时继续走其它候选
            }
        }
        if (!OperatingSystem.IsWindows())
        {
            var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userHome))
                candidates.Add(Path.Combine(userHome, ".local", "bin", "bh"));
        }
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            foreach (var name in scriptNames)
                candidates.Add(Path.Combine(dir.FullName, "tools", "bh", name));
            dir = dir.Parent;
        }
        return candidates.FirstOrDefault(File.Exists) ?? "";
    }

    /// <summary>执行 bh CLI，捕获合并后的 stdout/stderr（用于错误提示）。</summary>
    public static async Task<(int Code, string Output)> RunAsync(
        string bhPath, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (bhPath.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) || OperatingSystem.IsWindows())
        {
            psi.FileName = "pwsh";
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(bhPath);
        }
        else
        {
            psi.FileName = "/bin/bash";
            psi.ArgumentList.Add(bhPath);
        }
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("启动 bh 进程失败");
        var sb = new StringBuilder();
        void Capture(object? _, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            lock (sb)
            {
                sb.AppendLine(e.Data);
                if (sb.Length > 16000) sb.Remove(0, 8000);
            }
        }
        proc.OutputDataReceived += Capture;
        proc.ErrorDataReceived += Capture;
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        try
        {
            await proc.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* 进程可能已退出 */ }
            lock (sb) return (-1, sb.ToString() + "\n操作超时");
        }
        await Task.Delay(200);
        lock (sb) return (proc.ExitCode, sb.ToString());
    }

    public static string LastLine(string output, int maxLen)
    {
        var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var line = lines.LastOrDefault() ?? "";
        return line.Length <= maxLen ? line : line[^maxLen..];
    }
}
