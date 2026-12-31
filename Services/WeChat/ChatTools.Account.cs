using System.Diagnostics;
using System.Text;

namespace WeChatTools.Services.WeChat;

public static partial class ChatTools
{
    private sealed record WeChatProcessInfo(int Pid, string Name, string? Path, long Memory, DateTime? StartTime, bool HasWindow);

    private static List<WeChatProcessInfo> GetWeChatProcesses()
    {
        var list = new List<WeChatProcessInfo>();
        foreach (var name in new[] { "Weixin", "WeChat" })
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(name); }
            catch { continue; }
            foreach (var process in processes)
            {
                try
                {
                    string? path = null;
                    try { path = process.MainModule?.FileName; } catch { }
                    long memory = 0;
                    try { memory = process.WorkingSet64; } catch { }
                    DateTime? start = null;
                    try { start = process.StartTime; } catch { }
                    var hasWindow = false;
                    try { hasWindow = process.MainWindowHandle != IntPtr.Zero; } catch { }
                    list.Add(new WeChatProcessInfo(process.Id, name, path, memory, start, hasWindow));
                }
                catch
                {
                    // Process exited while enumerating.
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        return list.OrderBy(p => p.StartTime ?? DateTime.MaxValue).ThenBy(p => p.Pid).ToList();
    }

    private static bool TerminateWeChatProcess(int pid, bool force)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return true;
            if (!force && process.MainWindowHandle != IntPtr.Zero)
            {
                process.CloseMainWindow();
                if (process.WaitForExit(4000)) return true;
            }
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(4000);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? FindWeixinExe(string? preferred = null)
    {
        if (!string.IsNullOrWhiteSpace(preferred) && File.Exists(preferred)) return preferred;
        var status = WeChatDetector.Detect(force: true);
        if (!string.IsNullOrWhiteSpace(status.InstallPath) && File.Exists(status.InstallPath)) return status.InstallPath;
        var running = GetWeChatProcesses().FirstOrDefault(p => !string.IsNullOrEmpty(p.Path) && File.Exists(p.Path));
        return running?.Path;
    }

    // ───────────────────────── 环境检测 ─────────────────────────

    private static Task<ToolResult> RunEnvCheckAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var checkData = fields.GetValueOrDefault("dataDir", "true") != "false";
        var checkProcess = fields.GetValueOrDefault("process", "true") != "false";
        var sw = Stopwatch.StartNew();

        job.Log("正在检测微信安装路径…");
        var status = WeChatDetector.Detect(force: true);
        if (status.Installed)
            job.Log($"已找到 {Path.GetFileName(status.InstallPath)}（版本 {status.Version ?? "未知"}）", "ok");
        else
            job.Log("未找到微信安装路径，可能未安装或安装在特殊位置", "warn");

        var processes = new List<WeChatProcessInfo>();
        if (checkProcess)
        {
            job.Log("正在检查运行中的进程…");
            processes = GetWeChatProcesses();
            job.Log(processes.Count > 0 ? $"发现 {processes.Count} 个运行中的微信进程" : "当前没有运行中的微信进程", processes.Count > 0 ? "ok" : "warn");
        }

        var accounts = new List<WeChatAccount>();
        long dataBytes = 0;
        string? dataRoot = null;
        if (checkData)
        {
            job.Log("正在读取数据目录…");
            dataRoot = WeChatDataLocator.FindDataRoot();
            accounts = WeChatDataLocator.FindAccounts().ToList();
            if (accounts.Count > 0)
            {
                foreach (var account in accounts)
                {
                    ct.ThrowIfCancellationRequested();
                    dataBytes += GetDirectorySize(account.AccountDir, ct);
                }
                job.Log($"数据目录：{dataRoot}（{accounts.Count} 个账号，占用 {FormatSize(dataBytes)}）", "ok");
            }
            else
            {
                job.Log("未找到微信数据目录", "warn");
            }
        }

        job.Log("环境检测完成", "ok");
        var rows = new List<(string Key, string Value)>();
        rows.Add(("安装状态", status.Installed ? "已安装" : "未找到"));
        if (status.Installed)
        {
            rows.Add(("版本", $"{status.Version ?? "未知"}（{status.Edition ?? "未知"}）"));
            rows.Add(("安装路径", status.InstallPath ?? ""));
        }
        rows.Add(("运行状态", processes.Count > 0 ? $"运行中（{processes.Count} 个进程）" : "未运行"));
        if (checkProcess && processes.Count > 0)
        {
            foreach (var p in processes.Take(8))
                rows.Add(($"进程 {p.Name}.exe", $"PID {p.Pid} · {FormatSize(p.Memory)}" + (p.HasWindow ? " · 主窗口" : "")));
            if (processes.Count > 8) rows.Add(("其余进程", $"另有 {processes.Count - 8} 个"));
        }
        if (checkData)
        {
            rows.Add(("数据根目录", dataRoot ?? "未找到"));
            rows.Add(("数据占用", accounts.Count > 0 ? FormatSize(dataBytes) : "—"));
            rows.Add(("账号数量", $"{accounts.Count} 个"));
            foreach (var account in accounts)
                rows.Add(("账号", $"{account.Wxid}（{account.AccountDir}）"));
        }

        var lines = new List<string>
        {
            $"版本 · {(status.Installed ? $"{status.Version ?? "未知"}（{status.Edition ?? "未知"}）" : "未检测到微信")}",
            $"进程 · {(checkProcess ? $"{processes.Count} 个" + (processes.Count > 0 ? "运行中" : "") : "未检查")}",
            $"数据目录 · {(checkData ? (dataRoot ?? "未找到") : "未检查")}",
        };
        if (status.Installed) lines.Add($"安装路径 · {status.InstallPath}");
        if (checkData && accounts.Count > 0) lines.Add($"数据占用 · {FormatSize(dataBytes)}（{accounts.Count} 个账号）");
        lines.Add($"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒");

        return Task.FromResult(new ToolResult(status.Installed ? "微信环境正常" : "未检测到微信", lines, BuildKeyValueTable(rows)));
    }

    private static long GetDirectorySize(string dir, CancellationToken ct = default)
    {
        long total = 0;
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in Directory.EnumerateFiles(dir, "*", options))
            {
                if ((++_sizeProbe % 2000) == 0) ct.ThrowIfCancellationRequested();
                try { total += new FileInfo(file).Length; } catch { }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return total;
    }

    [ThreadStatic]
    private static int _sizeProbe;

    // ───────────────────────── 进程管理 ─────────────────────────

    private static async Task<ToolResult> RunProcessManagerAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var action = fields.GetValueOrDefault("action", "restart");
        var force = fields.GetValueOrDefault("force", "false") == "true";
        var sw = Stopwatch.StartNew();
        job.Log("正在枚举微信进程…");
        var processes = GetWeChatProcesses();
        job.Log(processes.Count > 0
            ? $"发现 {processes.Count} 个微信进程（PID {string.Join(" / ", processes.Take(8).Select(p => p.Pid))}{(processes.Count > 8 ? " …" : "")}）"
            : "当前没有运行中的微信进程");

        if (processes.Count == 0 && action != "restart")
            return new ToolResult("没有运行中的微信进程", ["进程数量 · 0 个", $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒"], "<div class=\"report-empty\">当前没有运行中的微信进程。</div>");

        var targets = new List<int>();
        if (action == "kill-extra")
        {
            var windows = processes.Where(p => p.HasWindow).OrderBy(p => p.StartTime ?? DateTime.MaxValue).ToList();
            if (windows.Count <= 1)
            {
                job.Log($"没有发现多开实例（检测到 {windows.Count} 个微信主窗口）", "warn");
                var rows = processes.Select(p => ("进程", $"PID {p.Pid} · {FormatSize(p.Memory)}" + (p.HasWindow ? " · 主窗口" : ""))).ToList();
                return new ToolResult("没有发现多开实例", ["进程数量 · " + processes.Count + " 个", "主窗口 · " + windows.Count + " 个", $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒"], BuildKeyValueTable(rows));
            }
            targets = windows.Skip(1).Select(p => p.Pid).ToList();
            job.Log($"保留最早的实例（PID {windows[0].Pid}），准备结束其余 {targets.Count} 个多开实例");
        }
        else
        {
            targets = processes.Select(p => p.Pid).ToList();
        }

        job.Log("正在结束微信进程…");
        var ended = 0;
        foreach (var pid in targets)
        {
            ct.ThrowIfCancellationRequested();
            if (TerminateWeChatProcess(pid, force)) ended++;
        }
        await Task.Delay(600, ct);
        var remaining = GetWeChatProcesses();
        job.Log(remaining.Count == 0 ? "进程已全部结束" : $"已结束 {ended} 个进程，仍有 {remaining.Count} 个进程在运行", remaining.Count == 0 ? "ok" : "warn");

        int? newPid = null;
        if (action == "restart")
        {
            job.Log("正在重新启动微信…");
            var exe = FindWeixinExe(processes.FirstOrDefault(p => !string.IsNullOrEmpty(p.Path))?.Path);
            if (exe is null) throw new InvalidOperationException("已结束微信进程，但未找到 Weixin.exe 路径，请手动重新打开微信。");
            var started = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                UseShellExecute = true,
            });
            newPid = started?.Id;
            job.Log($"微信已重新启动（PID {newPid}）", "ok");
        }

        var lines = new List<string>
        {
            $"操作 · {action switch { "kill-all" => "结束全部进程", "kill-extra" => "仅结束多开实例", _ => "重启微信" }}",
            $"结束进程 · {ended} 个",
            $"剩余进程 · {remaining.Count} 个",
        };
        if (newPid is not null) lines.Add($"新进程 PID · {newPid}");
        lines.Add($"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒");
        var title = action switch { "kill-all" => "微信进程已全部结束", "kill-extra" => $"已结束 {ended} 个多开实例", _ => "微信已重启" };
        var html = BuildKeyValueTable(new[]
        {
            ("操作", lines[0].Split(" · ", 2)[1]),
            ("结束进程", $"{ended} 个"),
            ("剩余进程", $"{remaining.Count} 个"),
            ("新进程 PID", newPid?.ToString() ?? "—"),
        });
        return new ToolResult(title, lines, html);
    }

    // ───────────────────────── 微信多开 ─────────────────────────

    private static async Task<ToolResult> RunMultiOpenAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var status = WeChatDetector.Detect(force: true);
        var exe = fields.GetValueOrDefault("path", "").Trim();
        exe = ToolCatalog.ResolveTokens(exe, status);
        if (string.IsNullOrWhiteSpace(exe)) exe = FindWeixinExe() ?? "";
        job.Log("正在读取微信安装路径…");
        if (!File.Exists(exe)) throw new InvalidOperationException("未找到微信程序，请填写正确的 Weixin.exe 路径。");
        var version = FileVersionInfo.GetVersionInfo(exe).FileVersion ?? "未知";
        job.Log($"已定位 {Path.GetFileName(exe)}（版本 {version}）");
        var count = int.TryParse(fields.GetValueOrDefault("count", "2"), out var c) ? Math.Clamp(c, 2, 10) : 2;
        var interval = int.TryParse(fields.GetValueOrDefault("interval", "0"), out var iv) ? Math.Clamp(iv, 0, 5) : 0;

        var existing = GetWeChatProcesses();
        if (existing.Count > 0)
            job.Log($"检测到微信正在运行（{existing.Count} 个进程）；多开建议先完全退出微信，否则新实例可能只激活已有窗口", "warn");

        job.Log("正在启动微信实例…");
        var started = new List<(int Index, int Pid)>();
        for (var n = 1; n <= count; n++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var process = Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                    UseShellExecute = true,
                });
                started.Add((n, process?.Id ?? 0));
                job.Log($"已启动第 {n} 个实例（PID {process?.Id}）");
            }
            catch (Exception ex)
            {
                job.Log($"第 {n} 个实例启动失败：{ex.Message}", "warn");
            }
            if (n < count)
            {
                if (interval > 0)
                {
                    job.Log($"等待 {interval} 秒后启动下一个实例…");
                    await Task.Delay(interval * 1000, ct);
                }
                else
                {
                    await Task.Delay(150, ct);
                }
            }
        }
        await Task.Delay(800, ct);
        var now = GetWeChatProcesses();
        job.Log($"多开完成，共启动 {started.Count(p => p.Pid > 0)} 个实例", started.Count > 0 ? "ok" : "warn");

        var lines = new List<string>();
        for (var i = 0; i < started.Count; i++)
            lines.Add($"实例 {started[i].Index} · PID {(started[i].Pid > 0 ? started[i].Pid.ToString() : "未知")} · 已启动");
        lines.Add($"当前微信进程 · {now.Count} 个");
        lines.Add($"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒");
        var html = BuildKeyValueTable(new[]
        {
            ("程序", exe),
            ("版本", version),
            ("启动实例", $"{started.Count(p => p.Pid > 0)} 个"),
            ("当前进程", $"{now.Count} 个"),
            ("提示", existing.Count > 0 ? "检测到已有微信在运行，如未出现新窗口请先退出微信再试" : "已按间隔连续启动多个实例"),
        });
        return new ToolResult($"已启动 {started.Count(p => p.Pid > 0)} 个微信实例", lines, html);
    }

    // ───────────────────────── 账号切换 ─────────────────────────

    private static async Task<ToolResult> RunAccountSwitchAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var target = fields.GetValueOrDefault("target", "auto");
        var mode = fields.GetValueOrDefault("mode", "restart");
        var backup = fields.GetValueOrDefault("backup", "true") != "false";

        job.Log("正在读取已保存的账号配置…");
        var accounts = WeChatDataLocator.FindAccounts().ToList();
        var dataRoot = WeChatDataLocator.FindDataRoot();
        var loginRoot = dataRoot is null ? null : Path.Combine(dataRoot, "all_users", "login");
        var savedLogins = new List<string>();
        if (loginRoot is not null && Directory.Exists(loginRoot))
        {
            try
            {
                savedLogins = Directory.EnumerateDirectories(loginRoot, "*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
                    .Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).ToList();
            }
            catch
            {
                // Ignore unreadable login state directories.
            }
        }
        var known = accounts.Select(a => a.Wxid).Concat(savedLogins).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        job.Log(known.Count > 0 ? $"找到 {known.Count} 个已保存账号：{string.Join("、", known)}" : "未找到已保存的账号记录", known.Count > 0 ? "ok" : "warn");

        if (target == "other" && known.Count < 2)
            job.Log("只发现 1 个已保存账号，无法自动切换到其他账号；可在重启后的登录界面选择「切换账号」", "warn");
        else if (target == "new")
            job.Log("重启微信后请在登录界面选择「登录其他账号」扫码登录新账号");
        else if (target == "other")
            job.Log("重启微信后请在登录界面选择另一个已保存账号登录");

        string? backupDir = null;
        if (backup)
        {
            job.Log("正在备份当前账号登录状态…");
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            backupDir = Path.Combine(ResolveOutputDir("", "backup"), "account_" + stamp);
            Directory.CreateDirectory(backupDir);
            var copied = 0;
            try
            {
                if (dataRoot is not null)
                {
                    foreach (var sub in new[] { Path.Combine("all_users", "login"), Path.Combine("all_users", "config") })
                    {
                        var src = Path.Combine(dataRoot, sub);
                        if (!Directory.Exists(src)) continue;
                        CopyDirectorySimple(src, Path.Combine(backupDir, sub), ref copied);
                    }
                }
                var active = WeChatDataLocator.FindActiveAccount();
                if (active is not null)
                {
                    var cfgDir = Path.Combine(active.AccountDir, "config");
                    if (Directory.Exists(cfgDir)) CopyDirectorySimple(cfgDir, Path.Combine(backupDir, "config_" + active.Wxid), ref copied);
                }
                File.WriteAllText(Path.Combine(backupDir, "accounts.txt"), string.Join(Environment.NewLine, known), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                job.Log($"备份部分失败：{ex.Message}", "warn");
            }
            job.Log($"备份完成：{backupDir}（{copied} 个文件）", "ok");
        }

        job.Log("正在关闭当前微信进程…");
        var procs = GetWeChatProcesses();
        var closed = 0;
        foreach (var p in procs)
        {
            ct.ThrowIfCancellationRequested();
            if (TerminateWeChatProcess(p.Pid, force: false)) closed++;
        }
        await Task.Delay(800, ct);
        job.Log(closed > 0 ? $"已关闭 {closed} 个微信进程" : "微信当前未运行", "ok");

        int? newPid = null;
        if (mode == "restart")
        {
            job.Log("正在启动微信…");
            var exe = FindWeixinExe(procs.FirstOrDefault(p => !string.IsNullOrEmpty(p.Path))?.Path);
            if (exe is null) throw new InvalidOperationException("未找到 Weixin.exe，无法自动重启微信，请手动打开微信。");
            var started = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                UseShellExecute = true,
            });
            newPid = started?.Id;
            job.Log($"微信已重新启动（PID {newPid}），请在登录界面选择要登录的账号", "ok");
        }
        else
        {
            job.Log("已退出当前账号（微信已关闭），重新打开微信后可在登录界面切换账号", "ok");
        }

        var lines = new List<string>
        {
            $"切换方式 · {(mode == "restart" ? "重启微信并切换" : "仅退出当前账号")}",
            $"已保存账号 · {(known.Count > 0 ? string.Join("、", known) : "无")}",
            $"登录状态备份 · {(backupDir is null ? "未备份" : "已保存")}",
        };
        if (backupDir is not null) lines.Add($"备份位置 · {backupDir}");
        if (newPid is not null) lines.Add($"新进程 PID · {newPid}");
        lines.Add("提示 · 微信 4.x 切换账号需要在登录界面扫码确认");
        lines.Add($"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒");
        var title = mode == "restart" ? "微信已重启，请在登录界面切换账号" : "已退出当前账号";
        var html = BuildKeyValueTable(new[]
        {
            ("切换方式", mode == "restart" ? "重启微信并切换" : "仅退出当前账号"),
            ("已保存账号", known.Count > 0 ? string.Join("、", known) : "无"),
            ("登录状态备份", backupDir ?? "未备份"),
            ("新进程 PID", newPid?.ToString() ?? "—"),
        });
        return new ToolResult(title, lines, html);
    }

    private static void CopyDirectorySimple(string source, string target, ref int copied)
    {
        Directory.CreateDirectory(target);
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        try
        {
            foreach (var file in Directory.EnumerateFiles(source, "*", options))
            {
                try
                {
                    File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
                    copied++;
                }
                catch
                {
                    // Skip locked or unreadable files.
                }
            }
            foreach (var dir in Directory.EnumerateDirectories(source, "*", options))
                CopyDirectorySimple(dir, Path.Combine(target, Path.GetFileName(dir)), ref copied);
        }
        catch
        {
            // Skip directories that cannot be enumerated.
        }
    }
}
