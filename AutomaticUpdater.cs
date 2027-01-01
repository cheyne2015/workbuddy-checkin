using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WorkBuddyAutoClaim;

internal sealed record GitHubReleaseAsset(string Name, Uri DownloadUri, long Size, string Sha256);
internal sealed record GitHubReleaseInfo(Version Version, string Tag, GitHubReleaseAsset Asset);
internal sealed record AutomaticUpdateResult(bool UpdateAvailable, bool Staged, string Message, string? Version = null);

internal sealed class UpdateApplyPlan
{
    public int SchemaVersion { get; set; } = 1;
    public int ParentProcessId { get; set; }
    public string StagedRoot { get; set; } = "";
    public string TargetRoot { get; set; } = "";
    public string ExpectedExeSha256 { get; set; } = "";
    public string HandoffEvent { get; set; } = "";
    public string ArchivePath { get; set; } = "";
    public Dictionary<string, string> FileHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal static class AutomaticUpdater
{
    private const string DaemonReadyEventName = "WorkBuddyAutoClaim.DaemonReady";
    private const string OfficialRepository = "cheyne2015/workbuddy-checkin";
    private static readonly TimeSpan DaemonReadyTimeout = TimeSpan.FromSeconds(10);
    private const int MaximumReleaseMetadataBytes = 1_048_576;
    private const int MaximumArchiveBytes = 100 * 1024 * 1024;
    private const long MaximumExtractedBytes = 200L * 1024 * 1024;
    private const int MaximumArchiveEntries = 200;
    private static readonly HashSet<string> DownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com", "api.github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    };
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly string[] RuntimeFiles =
    [
        "WorkBuddyAutoClaim.exe", "WorkBuddyAutoClaim.dll", "WorkBuddyAutoClaim.deps.json",
        "WorkBuddyAutoClaim.runtimeconfig.json", "CommunityToolkit.WinUI.Notifications.dll",
        "Microsoft.Windows.SDK.NET.dll", "WinRT.Runtime.dll"
    ];
    private static readonly HashSet<string> AllowedPackageFiles = new(
        RuntimeFiles.Concat(["workbuddy-ocr.ps1", "config.example.json"]).Select(name => Path.Combine("release", name))
            .Concat(["install.cmd", "uninstall.cmd", "README.md", "QUICKSTART-ZH.txt", "THIRD_PARTY_NOTICES.md",
                @"docs\images\tray-icon.png", @"docs\images\dashboard-overview.png",
                @"docs\images\dashboard-overview-growth.png", @"docs\images\dashboard-overview-settings.png"]),
        StringComparer.OrdinalIgnoreCase);
    private static readonly string ResultPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WorkBuddyAutoClaim", "update-result.json");

    internal static AutomaticUpdateResult CheckDownloadAndStage(Config config, string currentExecutable,
        HttpMessageHandler? handler = null)
    {
        var repository = NormalizeRepository(config.UpdateGitHubRepository);
        var targetRoot = ResolveInstallRoot(currentExecutable);
        var elevate = RequiresElevation(targetRoot) && !IsAdministrator();
        if ((elevate || IsAdministrator()) && !string.Equals(repository, OfficialRepository, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("受保护目录只允许从项目官方仓库自动更新。");
        var currentVersion = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0);
        using var client = CreateClient(handler);
        var metadataUri = new Uri($"https://api.github.com/repos/{repository}/releases/latest");
        var metadata = DownloadBytes(client, metadataUri, MaximumReleaseMetadataBytes, allowGitHubRedirects: false);
        var release = ParseRelease(Encoding.UTF8.GetString(metadata), currentVersion);
        if (release is null) return new AutomaticUpdateResult(false, false, "当前已是最新版本。");

        var updateRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WorkBuddyAutoClaim", "updates", "v" + release.Version + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(updateRoot);
        var archivePath = Path.Combine(updateRoot, release.Asset.Name);
        var bytes = DownloadBytes(client, release.Asset.DownloadUri, MaximumArchiveBytes, allowGitHubRedirects: true);
        if (bytes.LongLength != release.Asset.Size)
            throw new InvalidDataException("GitHub Release 资源大小与元数据不一致。");
        var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actualHash), Convert.FromHexString(release.Asset.Sha256)))
            throw new InvalidDataException("GitHub Release SHA-256 校验失败，已拒绝安装。");
        File.WriteAllBytes(archivePath, bytes);

        var extracted = Path.Combine(updateRoot, "extracted");
        Directory.CreateDirectory(extracted);
        var stagedRoot = ExtractVerifiedPackage(archivePath, extracted);
        var stagedExe = Path.Combine(stagedRoot, "release", "WorkBuddyAutoClaim.exe");
        ValidateStagedExecutable(stagedExe, release.Version);

        if (!PathsEqual(currentExecutable, InstalledExecutable(targetRoot)))
            throw new InvalidOperationException("自动更新要求标准 release 安装目录。");
        var plan = new UpdateApplyPlan
        {
            ParentProcessId = Environment.ProcessId,
            StagedRoot = stagedRoot,
            TargetRoot = targetRoot,
            ExpectedExeSha256 = Sha256File(stagedExe),
            HandoffEvent = "WorkBuddyAutoClaim.Update." + Guid.NewGuid().ToString("N"),
            ArchivePath = archivePath,
            FileHashes = PackageFiles(stagedRoot).ToDictionary(path => path, path => Sha256File(Path.Combine(stagedRoot, path)),
                StringComparer.OrdinalIgnoreCase)
        };
        var planPath = Path.Combine(updateRoot, "apply-plan.json");
        File.WriteAllText(planPath, JsonSerializer.Serialize(plan, JsonOptions), new UTF8Encoding(false));
        // Use the currently installed updater implementation, even when the incoming release is broken.
        var worker = Path.Combine(updateRoot, "worker");
        Directory.CreateDirectory(worker);
        foreach (var name in RuntimeFiles)
            File.Copy(Path.Combine(Path.GetDirectoryName(currentExecutable)!, name), Path.Combine(worker, name));
        using var handoff = new EventWaitHandle(false, EventResetMode.ManualReset, plan.HandoffEvent);
        using var ready = new EventWaitHandle(false, EventResetMode.AutoReset, DaemonReadyEventName);
        Process process;
        try
        {
            process = Process.Start(CreateWorkerStartInfo(Path.Combine(worker, "WorkBuddyAutoClaim.exe"), planPath, elevate))
                ?? throw new InvalidOperationException("无法启动更新交接进程。");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new AutomaticUpdateResult(true, false, "已取消管理员确认，当前守护继续运行。", release.Version.ToString());
        }
        using var workerProcess = process;
        var deadline = Stopwatch.StartNew();
        while (!handoff.WaitOne(200))
        {
            if (workerProcess.HasExited || deadline.Elapsed > TimeSpan.FromSeconds(45))
                throw new InvalidOperationException("更新器未接受交接，当前守护继续运行。");
        }
        return new AutomaticUpdateResult(true, true, $"已下载并验证 v{release.Version}，准备自动更新。", release.Version.ToString());
    }

    internal static int ApplyUpdatePlan(string? planPath) => ApplyUpdatePlan(planPath, null);

    private sealed record IsolatedUpdate(string ReadyEvent, string TaskName, string BackupPath, Action<string, bool> Report);

    private static int ApplyUpdatePlan(string? planPath, IsolatedUpdate? isolated)
    {
        var report = isolated?.Report ?? WriteResult;
        try
        {
            if (string.IsNullOrWhiteSpace(planPath) || !File.Exists(planPath)) return 2;
            var updateRoot = Path.GetFullPath(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WorkBuddyAutoClaim", "updates")) + Path.DirectorySeparatorChar;
            var fullPlanPath = Path.GetFullPath(planPath);
            if (!fullPlanPath.StartsWith(updateRoot, StringComparison.OrdinalIgnoreCase)) return 2;
            var plan = JsonSerializer.Deserialize<UpdateApplyPlan>(File.ReadAllText(planPath, Encoding.UTF8));
            if (plan is null || plan.SchemaVersion != 1 || plan.ParentProcessId <= 0 ||
                !Regex.IsMatch(plan.HandoffEvent, @"\AWorkBuddyAutoClaim\.Update\.[a-f0-9]{32}\z")) return 2;
            var stagedRoot = Path.GetFullPath(plan.StagedRoot);
            if (!stagedRoot.StartsWith(updateRoot, StringComparison.OrdinalIgnoreCase)) return 2;
            var targetExe = InstalledExecutable(plan.TargetRoot);
            RejectReparsePoints(targetExe);
            RejectReparsePoints(stagedRoot);
            using var parent = Process.GetProcessById(plan.ParentProcessId);
            if (!PathsEqual(parent.MainModule?.FileName, targetExe) || parent.SessionId != Process.GetCurrentProcess().SessionId)
                return 2;
            using var handoff = EventWaitHandle.OpenExisting(plan.HandoffEvent);
            using var ready = EventWaitHandle.OpenExisting(isolated?.ReadyEvent ?? DaemonReadyEventName);
            using var task = UpdateTask.Open(targetExe, isolated?.TaskName ?? "WorkBuddy Auto Claim");
            if (IsAdministrator() && task?.Enabled != true)
                throw new InvalidOperationException("受保护目录需要已启用且指向本安装的普通权限登录任务。");
            if (IsAdministrator() && isolated is null) VerifyOfficialArchive(plan, updateRoot, targetExe);
            ValidatePackage(plan);
            var backup = isolated?.BackupPath ?? Path.Combine(Path.GetDirectoryName(ResultPath)!, "update-backups",
                DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(backup);
            task?.SaveDefinition(Path.Combine(backup, "task.xml"));
            try
            {
                task?.Suspend();
                handoff.Set();
                return ExecuteApplyPlan(plan, _ => parent.WaitForExit(120_000) && CountInstalledProcesses(targetExe) == 0,
                    path => StartDaemon(path, ready, task), report, backup,
                    beforeRollback: () => task?.StopForRollback());
            }
            finally { task?.RestoreEnabled(); }
        }
        catch (Exception ex) { report("自动更新交接失败：" + ex.Message, false); return 1; }
    }

    private static void VerifyOfficialArchive(UpdateApplyPlan plan, string updateRoot, string targetExe)
    {
        var path = Path.GetFullPath(plan.ArchivePath);
        if (!path.StartsWith(updateRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("待校验的 ZIP 不在更新目录中。");
        RejectReparsePoints(path);
        using var client = CreateClient(null);
        var uri = new Uri($"https://api.github.com/repos/{OfficialRepository}/releases/latest");
        var metadata = DownloadBytes(client, uri, MaximumReleaseMetadataBytes, allowGitHubRedirects: false);
        var current = new Version(FileVersionInfo.GetVersionInfo(targetExe).FileVersion!);
        var release = ParseRelease(Encoding.UTF8.GetString(metadata), current)
            ?? throw new InvalidDataException("官方仓库没有可安装的新版本。");
        using var stream = File.OpenRead(path);
        if (stream.Length != release.Asset.Size ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(stream)), release.Asset.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("管理员交接时的官方 ZIP 校验失败。");
        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var prefix = $"WorkBuddyAutoClaim-v{release.Version}/";
        var trusted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries.Where(entry => entry.Name.Length != 0))
        {
            if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidDataException("官方 ZIP 根目录与版本不符。");
            var relative = entry.FullName[prefix.Length..].Replace('/', Path.DirectorySeparatorChar);
            if (!AllowedPackageFiles.Contains(relative)) throw new InvalidDataException("官方 ZIP 文件清单无效。");
            using var content = entry.Open();
            trusted.Add(relative, Convert.ToHexString(SHA256.HashData(content)));
        }
        plan.FileHashes = trusted;
        plan.ExpectedExeSha256 = trusted[Path.Combine("release", "WorkBuddyAutoClaim.exe")];
    }

    internal static ProcessStartInfo CreateWorkerStartInfo(string executable, string planPath, bool elevate)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = elevate,
            Verb = elevate ? "runas" : "",
            CreateNoWindow = !elevate,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        info.ArgumentList.Add("--apply-update");
        info.ArgumentList.Add(planPath);
        return info;
    }

    private static bool RequiresElevation(string root)
    {
        var directories = new[] { root, Path.Combine(root, "release") };
        foreach (var directory in directories)
        {
            try
            {
                using var probe = new FileStream(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp"),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (UnauthorizedAccessException) { return true; }
        }
        return false;
    }

    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static string InstalledExecutable(string root) =>
        Path.GetFullPath(Path.Combine(root, "release", "WorkBuddyAutoClaim.exe"));

    private static bool PathsEqual(string? a, string b) =>
        a is not null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static int CountInstalledProcesses(string executable)
    {
        var count = 0;
        foreach (var process in Process.GetProcessesByName("WorkBuddyAutoClaim"))
        {
            using (process)
            {
                try { if (PathsEqual(process.MainModule?.FileName, executable)) count++; }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
            }
        }
        return count;
    }

    private sealed class UpdateTask(object task, string executable, bool enabled) : IDisposable
    {
        private dynamic Task => task;
        internal bool Enabled { get; } = enabled;

        internal static UpdateTask? Open(string executable, string name)
        {
            object? service = null, folder = null, registered = null, definition = null, actions = null,
                action = null, principal = null;
            try
            {
                service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!);
                ((dynamic)service!).Connect();
                folder = ((dynamic)service).GetFolder("\\");
                registered = ((dynamic)folder).GetTask(name);
                definition = ((dynamic)registered).Definition;
                actions = ((dynamic)definition).Actions;
                if ((int)((dynamic)actions).Count != 1) return null;
                action = ((dynamic)actions).Item(1);
                principal = ((dynamic)definition).Principal;
                if ((int)((dynamic)action).Type != 0 ||
                    !PathsEqual(((string)((dynamic)action).Path).Trim('"'), executable) ||
                    ((string)((dynamic)action).Arguments).Trim() != "--daemon" ||
                    (int)((dynamic)principal).RunLevel != 0 || (int)((dynamic)principal).LogonType != 3)
                    return null;
                var result = new UpdateTask(registered, executable, (bool)((dynamic)registered).Enabled);
                registered = null;
                return result;
            }
            catch (COMException ex) when (Program.IsTaskNotFoundHResult(ex.HResult)) { return null; }
            finally
            {
                foreach (var item in new[] { principal, action, actions, definition, registered, folder, service })
                    if (item is not null) Marshal.FinalReleaseComObject(item);
            }
        }

        internal void Suspend() { if (Enabled) Task.Enabled = false; }
        internal void SaveDefinition(string path) => File.WriteAllText(path, (string)Task.Xml, Encoding.Unicode);
        internal void RestoreEnabled() { if ((bool)Task.Enabled != Enabled) Task.Enabled = Enabled; }
        internal void Start()
        {
            RestoreEnabled();
            object running = Task.Run(null);
            Marshal.FinalReleaseComObject(running);
        }
        internal void StopForRollback()
        {
            Suspend();
            if (!Enabled) return;
            if (CountInstalledProcesses(executable) > 0)
            {
                try { Task.Stop(0); }
                catch (COMException) { /* The task can forbid hard termination. Stop only the verified executable below. */ }
                foreach (var process in Process.GetProcessesByName("WorkBuddyAutoClaim"))
                {
                    using (process)
                    {
                        try { if (PathsEqual(process.MainModule?.FileName, executable)) process.Kill(); }
                        catch (InvalidOperationException) { }
                        catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
                    }
                }
            }
            var deadline = Stopwatch.StartNew();
            while (CountInstalledProcesses(executable) > 0 && deadline.Elapsed < DaemonReadyTimeout)
                Thread.Sleep(100);
            if (CountInstalledProcesses(executable) > 0) throw new InvalidOperationException("新版守护仍占用安装文件。");
        }
        public void Dispose() => Marshal.FinalReleaseComObject(task);
    }

    internal static int ExecuteApplyPlan(UpdateApplyPlan plan, Func<int, bool> waitForParent,
        Action<string> startDaemon, Action<string, bool> writeResult, string? backupRoot = null,
        Action? beforeRollback = null)
    {
        if (!waitForParent(plan.ParentProcessId))
        {
            writeResult("旧守护未在期限内退出，未替换文件。", false);
            return 3;
        }
        var targetExe = InstalledExecutable(plan.TargetRoot);
        try
        {
            ApplyFiles(plan.StagedRoot, plan.TargetRoot, plan.ExpectedExeSha256, backupRoot,
                afterInstall: () => startDaemon(targetExe), beforeRollback: beforeRollback, expectedFiles: plan.FileHashes);
            writeResult("自动更新安装成功，已重新启动守护。", true);
            return 0;
        }
        catch (Exception ex)
        {
            var recovery = ex.Message.Contains("回滚未完全成功", StringComparison.Ordinal)
                ? "自动更新安装失败，且原文件未能完全恢复："
                : "自动更新安装失败，原文件已恢复：";
            Exception? restartError = null;
            if (File.Exists(targetExe) && !ex.Message.Contains("回滚未完全成功", StringComparison.Ordinal))
            {
                try { startDaemon(targetExe); }
                catch (Exception restoreFailure) { restartError = restoreFailure; }
            }
            if (restartError is not null)
            {
                writeResult(recovery + ex.Message + "；旧守护恢复失败，请手动启动程序：" + restartError.Message, false);
                return 5;
            }
            writeResult(recovery + ex.Message, false);
            return 1;
        }
    }

    internal static string? ConsumeResult()
    {
        try
        {
            if (!File.Exists(ResultPath)) return null;
            var result = File.ReadAllText(ResultPath, Encoding.UTF8);
            File.Delete(ResultPath);
            return result;
        }
        catch { return null; }
    }

    private static void WriteResult(string message, bool success)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ResultPath)!);
            File.WriteAllText(ResultPath, (success ? "成功：" : "失败：") + message, new UTF8Encoding(false));
            File.AppendAllText(Path.Combine(Path.GetDirectoryName(ResultPath)!, "update-history.log"),
                $"{DateTimeOffset.Now:O} {(success ? "成功" : "失败")} {message}{Environment.NewLine}", Encoding.UTF8);
        }
        catch { }
    }

    private static void StartDaemon(string targetExe, EventWaitHandle ready, UpdateTask? task)
    {
        while (ready.WaitOne(0)) { }
        using var process = task?.Enabled == true ? null : Process.Start(new ProcessStartInfo(targetExe, "--daemon")
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(targetExe)!
        });
        if (task?.Enabled == true) task.Start();
        else if (process is null) throw new InvalidOperationException("无法启动更新后的守护进程。");
        try
        {
            if (!ready.WaitOne(DaemonReadyTimeout))
                throw new InvalidOperationException("等待守护就绪信号超时。");
            Thread.Sleep(300);
            if (CountInstalledProcesses(targetExe) != 1)
                throw new InvalidOperationException("未确认目标路径的单个守护进程就绪。");
        }
        catch
        {
            if (process is { HasExited: false })
            {
                process.Kill();
                if (!process.WaitForExit(10_000)) throw new InvalidOperationException("未能停止启动失败的守护。");
            }
            throw;
        }
    }

    internal static GitHubReleaseInfo? ParseRelease(string json, Version currentVersion)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean() ||
            root.TryGetProperty("prerelease", out var prerelease) && prerelease.GetBoolean()) return null;
        var tag = root.GetProperty("tag_name").GetString() ?? throw new InvalidDataException("Release 缺少 tag_name。");
        var versionText = tag.StartsWith('v') ? tag[1..] : tag;
        if (!Version.TryParse(versionText, out var version) || version <= currentVersion) return null;
        var expectedName = $"WorkBuddyAutoClaim-v{version}.zip";
        foreach (var element in root.GetProperty("assets").EnumerateArray())
        {
            if (!string.Equals(element.GetProperty("name").GetString(), expectedName, StringComparison.Ordinal)) continue;
            var uri = new Uri(element.GetProperty("browser_download_url").GetString() ?? "");
            if (uri.Scheme != Uri.UriSchemeHttps || !DownloadHosts.Contains(uri.Host))
                throw new InvalidDataException("Release 下载地址不是受信任的 GitHub HTTPS 域名。");
            var size = element.GetProperty("size").GetInt64();
            if (size is <= 0 or > MaximumArchiveBytes) throw new InvalidDataException("Release 资源大小异常。");
            var digest = element.GetProperty("digest").GetString() ?? "";
            if (!Regex.IsMatch(digest, @"\Asha256:[0-9a-f]{64}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new InvalidDataException("Release 缺少 GitHub 提供的 SHA-256 digest。");
            return new GitHubReleaseInfo(version, tag,
                new GitHubReleaseAsset(expectedName, uri, size, digest[7..].ToLowerInvariant()));
        }
        throw new InvalidDataException($"Release 中缺少预期安装包 {expectedName}。");
    }

    internal static string ExtractVerifiedPackage(string archivePath, string destination)
    {
        var destinationRoot = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        long total = 0;
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count is 0 or > MaximumArchiveEntries) throw new InvalidDataException("Release 文件数量异常。");
        foreach (var entry in archive.Entries)
        {
            total += entry.Length;
            if (total > MaximumExtractedBytes) throw new InvalidDataException("Release 解压总量超出限制。");
            var output = Path.GetFullPath(Path.Combine(destination, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
            if (!output.StartsWith(destinationRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Release ZIP 包含路径穿越条目。");
            if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(output); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            using var source = entry.Open();
            using var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            source.CopyTo(target);
        }
        var roots = Directory.GetDirectories(destination);
        if (roots.Length != 1 || !File.Exists(Path.Combine(roots[0], "release", "WorkBuddyAutoClaim.exe")))
            throw new InvalidDataException("Release 包目录结构无效。");
        return roots[0];
    }

    private static string[] PackageFiles(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(root, path)).ToArray();

    private static void ValidatePackage(UpdateApplyPlan plan)
    {
        var files = PackageFiles(plan.StagedRoot);
        if (files.Length != plan.FileHashes.Count ||
            files.Any(path => !AllowedPackageFiles.Contains(path) || !plan.FileHashes.TryGetValue(path, out var digest) ||
                !string.Equals(Sha256File(Path.Combine(plan.StagedRoot, path)), digest, StringComparison.OrdinalIgnoreCase)) ||
            RuntimeFiles.Any(name => !plan.FileHashes.ContainsKey(Path.Combine("release", name))))
            throw new InvalidDataException("暂存文件清单或哈希校验失败。");
    }

    internal static void ApplyFiles(string stagedRoot, string targetRoot, string expectedExeSha256, string? backupRoot = null,
        Action? afterInstall = null, Action? beforeRollback = null, Dictionary<string, string>? expectedFiles = null)
    {
        stagedRoot = Path.GetFullPath(stagedRoot);
        targetRoot = Path.GetFullPath(targetRoot);
        if (Path.GetPathRoot(targetRoot)?.TrimEnd(Path.DirectorySeparatorChar) == targetRoot.TrimEnd(Path.DirectorySeparatorChar) ||
            !File.Exists(Path.Combine(stagedRoot, "release", "WorkBuddyAutoClaim.exe")))
            throw new InvalidDataException("更新目标或暂存目录无效。");
        var files = Directory.GetFiles(stagedRoot, "*", SearchOption.AllDirectories);
        if (files.Length > MaximumArchiveEntries) throw new InvalidDataException("更新文件数量异常。");
        backupRoot ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WorkBuddyAutoClaim", "update-backups", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
        backupRoot = Path.GetFullPath(backupRoot);
        var config = Path.Combine(targetRoot, "release", "config.json");
        RejectReparsePoints(config);
        RejectReparsePoints(backupRoot);
        var configHash = File.Exists(config) ? Sha256File(config) : null;
        var changes = new List<(string Source, string Target, string? Backup, string Digest)>();
        var applied = 0;
        var starting = false;
        try
        {
            foreach (var source in files)
            {
                var relative = Path.GetRelativePath(stagedRoot, source);
                if (!AllowedPackageFiles.Contains(relative))
                    throw new InvalidDataException("更新包包含未允许的文件：" + relative);
                var target = Path.GetFullPath(Path.Combine(targetRoot, relative));
                if (!target.StartsWith(targetRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("更新文件目标越界。");
                RejectReparsePoints(target);
                string? backup = null;
                if (File.Exists(target))
                {
                    backup = Path.Combine(backupRoot, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Copy(target, backup, overwrite: false);
                    if (Sha256File(target) != Sha256File(backup)) throw new IOException("旧文件备份校验失败。");
                }
                var digest = expectedFiles is { Count: > 0 } ? expectedFiles[relative] : Sha256File(source);
                changes.Add((source, target, backup, digest));
            }
            if (configHash is not null)
            {
                var savedConfig = Path.Combine(backupRoot, "release", "config.json");
                Directory.CreateDirectory(Path.GetDirectoryName(savedConfig)!);
                File.Copy(config, savedConfig);
                if (Sha256File(savedConfig) != configHash) throw new IOException("配置备份校验失败。");
            }
            foreach (var change in changes)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(change.Target)!);
                var temporary = change.Target + ".update-" + Guid.NewGuid().ToString("N");
                try
                {
                    File.Copy(change.Source, temporary);
                    if (!string.Equals(Sha256File(temporary), change.Digest, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("更新文件哈希校验失败。");
                    File.Move(temporary, change.Target, overwrite: true);
                    applied++;
                    if (!string.Equals(Sha256File(change.Target), change.Digest, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("安装文件哈希校验失败。");
                }
                finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch { } }
            }
            var installedExe = Path.Combine(targetRoot, "release", "WorkBuddyAutoClaim.exe");
            if (!string.Equals(Sha256File(installedExe), expectedExeSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("更新后的 EXE 哈希校验失败。");
            if ((File.Exists(config) ? Sha256File(config) : null) != configHash)
                throw new IOException("更新期间配置发生变化。");
            starting = true;
            afterInstall?.Invoke();
        }
        catch (Exception original)
        {
            var rollbackErrors = new List<Exception>();
            if (starting)
            {
                try { beforeRollback?.Invoke(); }
                catch (Exception ex) { rollbackErrors.Add(ex); }
            }
            foreach (var change in changes.Take(applied).Reverse())
            {
                try
                {
                    if (change.Backup is not null)
                    {
                        File.Copy(change.Backup, change.Target, overwrite: true);
                        if (Sha256File(change.Backup) != Sha256File(change.Target)) throw new IOException("回滚文件校验失败。");
                    }
                    else if (File.Exists(change.Target)) File.Delete(change.Target);
                }
                catch (Exception rollbackError) { rollbackErrors.Add(rollbackError); }
            }
            if (rollbackErrors.Count > 0)
                throw new InvalidOperationException("更新失败，且回滚未完全成功，请从 update-backups 手动恢复。",
                    new AggregateException([original, .. rollbackErrors]));
            throw;
        }
    }

    private static void RejectReparsePoints(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("更新目录包含重解析点。");
        }
    }

    private static void ValidateStagedExecutable(string path, Version expected)
    {
        if (!File.Exists(path)) throw new InvalidDataException("Release 缺少 WorkBuddyAutoClaim.exe。");
        var text = FileVersionInfo.GetVersionInfo(path).FileVersion ?? "";
        if (!Version.TryParse(text, out var actual) || actual.Major != expected.Major || actual.Minor != expected.Minor ||
            actual.Build != expected.Build) throw new InvalidDataException("Release EXE 版本与标签不一致。");
    }

    private static HttpClient CreateClient(HttpMessageHandler? handler)
    {
        var client = handler is null
            ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true)
            : new HttpClient(handler, disposeHandler: false);
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WorkBuddyAutoClaim-Updater/1.3.1");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    private static byte[] DownloadBytes(HttpClient client, Uri initial, int maximumBytes, bool allowGitHubRedirects)
    {
        var uri = initial;
        for (var redirect = 0; redirect <= 5; redirect++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !DownloadHosts.Contains(uri.Host))
                throw new InvalidDataException("更新器拒绝访问非 GitHub HTTPS 域名。");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var response = client.Send(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is not null)
            {
                if (!allowGitHubRedirects) throw new InvalidDataException("Release 元数据发生意外重定向。");
                uri = response.Headers.Location.IsAbsoluteUri ? response.Headers.Location : new Uri(uri, response.Headers.Location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > 0 && response.Content.Headers.ContentLength > maximumBytes)
                throw new InvalidDataException("下载内容超出限制。");
            using var stream = response.Content.ReadAsStream(cancellation.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            while (true)
            {
                var remaining = maximumBytes + 1 - (int)buffer.Length;
                if (remaining <= 0) throw new InvalidDataException("下载内容超出限制。");
                var read = stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, remaining)), cancellation.Token)
                    .AsTask().GetAwaiter().GetResult();
                if (read == 0) break;
                buffer.Write(chunk, 0, read);
            }
            if (buffer.Length > maximumBytes) throw new InvalidDataException("下载内容超出限制。");
            return buffer.ToArray();
        }
        throw new InvalidDataException("GitHub 下载重定向次数过多。");
    }

    private static string NormalizeRepository(string repository)
    {
        repository = repository.Trim().Trim('/');
        if (!Regex.IsMatch(repository, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant))
            throw new InvalidDataException("GitHub 更新仓库格式无效。");
        return repository;
    }

    private static string ResolveInstallRoot(string currentExecutable)
    {
        var directory = new FileInfo(currentExecutable).Directory ?? throw new InvalidOperationException("无法确定安装目录。");
        return string.Equals(directory.Name, "release", StringComparison.OrdinalIgnoreCase) && directory.Parent is not null
            ? directory.Parent.FullName
            : directory.FullName;
    }

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

#if ISOLATED_UPDATE_TEST
    internal static int RunIsolatedHarness(string[] args)
    {
        if (args.Length == 2 && args[0] == "--isolated-update-worker")
        {
            var id = args[1];
            if (!Guid.TryParseExact(id, "N", out _) || !IsAdministrator()) return 20;
            var folder = Path.Combine(AppContext.BaseDirectory, "..");
            var plan = Path.Combine(folder, "apply-plan.json");
            var evidence = Path.Combine(folder, "evidence.log");
            File.AppendAllText(evidence, $"worker elevated=true pid={Environment.ProcessId}\n");
            var result = ApplyUpdatePlan(plan, new IsolatedUpdate("WorkBuddyAutoClaim.TestReady." + id,
                "WorkBuddyAutoClaim-Update-Test-" + id, Path.Combine(folder, "backup"),
                (message, success) => File.AppendAllText(evidence, $"result={success} {message}\n")));
            File.AppendAllText(evidence, $"worker-exit={result}\n");
            return result;
        }

        if (args.Length != 1 || args[0] != "--daemon") return 21;
        var fixture = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "fixture-id.txt"));
        if (!File.Exists(fixture)) return 22;
        var fixtureId = File.ReadAllText(fixture).Trim();
        if (!Guid.TryParseExact(fixtureId, "N", out _)) return 23;
        var root = Path.GetDirectoryName(fixture)!;
        var evidencePath = Path.Combine(root, "evidence.log");
        var flavor = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "config.example.json")).Trim();
        File.AppendAllText(evidencePath, $"daemon={flavor} pid={Environment.ProcessId} elevated={IsAdministrator()}\n");
        if (flavor == "new-fails") return 24;
        using var ready = new EventWaitHandle(false, EventResetMode.AutoReset, "WorkBuddyAutoClaim.TestReady." + fixtureId);
        var handoffMarker = Path.Combine(root, "handoff-started.fixture");
        if (flavor == "old" && !File.Exists(handoffMarker))
        {
            var plan = new UpdateApplyPlan
            {
                ParentProcessId = Environment.ProcessId,
                TargetRoot = Path.Combine(root, "installed"),
                StagedRoot = Path.Combine(root, "staged"),
                HandoffEvent = "WorkBuddyAutoClaim.Update." + Guid.NewGuid().ToString("N")
            };
            plan.FileHashes = PackageFiles(plan.StagedRoot).ToDictionary(path => path,
                path => Sha256File(Path.Combine(plan.StagedRoot, path)), StringComparer.OrdinalIgnoreCase);
            plan.ExpectedExeSha256 = plan.FileHashes[Path.Combine("release", "WorkBuddyAutoClaim.exe")];
            File.WriteAllText(Path.Combine(root, "apply-plan.json"), JsonSerializer.Serialize(plan));
            var trigger = Path.Combine(root, "begin.fixture");
            for (var i = 0; i < 300 && !File.Exists(trigger); i++) Thread.Sleep(100);
            if (!File.Exists(trigger)) return 25;
            File.Delete(trigger);
            File.WriteAllText(handoffMarker, "");
            using var handoff = new EventWaitHandle(false, EventResetMode.ManualReset, plan.HandoffEvent);
            var worker = CreateWorkerStartInfo(Path.Combine(root, "worker", "WorkBuddyAutoClaim.exe"),
                Path.Combine(root, "apply-plan.json"), true);
            worker.ArgumentList.Clear();
            worker.ArgumentList.Add("--isolated-update-worker");
            worker.ArgumentList.Add(fixtureId);
            using var process = Process.Start(worker);
            if (!handoff.WaitOne(TimeSpan.FromSeconds(100))) return 26;
            File.AppendAllText(evidencePath, "old exited after handoff\n");
            return 0;
        }
        ready.Set();
        Thread.Sleep(TimeSpan.FromMinutes(3));
        return 0;
    }
#endif
}

internal static class AutomaticUpdateSelfTests
{
    internal static int RunOfflineProbe() =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "update-test.fixture")) &&
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "config.json")) == "preserve-me" &&
        !File.Exists(Path.Combine(AppContext.BaseDirectory, "reject-start.fixture")) ? 0 : 1;

    internal static int RunPublic()
    {
        Run();
        Console.WriteLine("自动更新离线测试通过：版本与包校验、单次提权入口、替换及启动失败回滚。");
        return 0;
    }

    internal static void Run()
    {
        var payload = Encoding.UTF8.GetBytes("fixture-package");
        var digest = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var metadata = $$"""{"tag_name":"v9.8.7","draft":false,"prerelease":false,"assets":[{"name":"WorkBuddyAutoClaim-v9.8.7.zip","browser_download_url":"https://github.com/cheyne2015/workbuddy-checkin/releases/download/v9.8.7/WorkBuddyAutoClaim-v9.8.7.zip","size":{{payload.Length}},"digest":"sha256:{{digest}}"}]}""";
        var release = AutomaticUpdater.ParseRelease(metadata, new Version(1, 3, 0));
        if (release?.Version != new Version(9, 8, 7) || release.Asset.Sha256 != digest)
            throw new InvalidOperationException("更新器必须选择较新稳定版并读取 GitHub digest。");
        if (AutomaticUpdater.ParseRelease(metadata, new Version(9, 8, 7)) is not null)
            throw new InvalidOperationException("相同版本不得重复更新。");

        var temp = Path.Combine(Path.GetTempPath(), "WorkBuddyUpdateSelfTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var package = Path.Combine(temp, "package.zip");
            var sourceRoot = Path.Combine(temp, "source", "WorkBuddyAutoClaim-v9.8.7");
            Directory.CreateDirectory(Path.Combine(sourceRoot, "release"));
            var fixtureExe = Path.Combine(sourceRoot, "release", "WorkBuddyAutoClaim.exe");
            File.Copy(Environment.ProcessPath!, fixtureExe);
            File.WriteAllText(Path.Combine(sourceRoot, "README.md"), "new", Encoding.UTF8);
            ZipFile.CreateFromDirectory(Path.Combine(temp, "source"), package);
            var extracted = Path.Combine(temp, "extracted");
            Directory.CreateDirectory(extracted);
            var stagedRoot = AutomaticUpdater.ExtractVerifiedPackage(package, extracted);
            var target = Path.Combine(temp, "target");
            Directory.CreateDirectory(Path.Combine(target, "release"));
            File.WriteAllText(Path.Combine(target, "release", "config.json"), "keep", Encoding.UTF8);
            File.WriteAllText(Path.Combine(target, "README.md"), "old", Encoding.UTF8);
            File.WriteAllText(Path.Combine(target, "release", "WorkBuddyAutoClaim.exe"), "old-exe", Encoding.UTF8);
            var exeHash = Sha256(fixtureExe);
            var rollbackBlocked = false;
            try { AutomaticUpdater.ApplyFiles(stagedRoot, target, new string('0', 64), Path.Combine(temp, "rollback-backup")); }
            catch (InvalidDataException) { rollbackBlocked = true; }
            if (!rollbackBlocked || File.ReadAllText(Path.Combine(target, "README.md"), Encoding.UTF8) != "old" ||
                File.ReadAllText(Path.Combine(target, "release", "WorkBuddyAutoClaim.exe"), Encoding.UTF8) != "old-exe")
                throw new InvalidOperationException("更新校验失败时必须恢复全部已覆盖文件。");
            AutomaticUpdater.ApplyFiles(stagedRoot, target, exeHash, Path.Combine(temp, "success-backup"));
            if (File.ReadAllText(Path.Combine(target, "release", "config.json"), Encoding.UTF8) != "keep" ||
                File.ReadAllText(Path.Combine(target, "README.md"), Encoding.UTF8) != "new" ||
                Sha256(Path.Combine(target, "release", "WorkBuddyAutoClaim.exe")) != exeHash)
                throw new InvalidOperationException("自动替换必须更新程序文件并保留用户 config.json。");

            var handoffTarget = Path.Combine(temp, "handoff-target");
            Directory.CreateDirectory(Path.Combine(handoffTarget, "release"));
            File.WriteAllText(Path.Combine(handoffTarget, "release", "WorkBuddyAutoClaim.exe"), "old", Encoding.UTF8);
            var plan = new UpdateApplyPlan
            {
                ParentProcessId = 123,
                StagedRoot = stagedRoot,
                TargetRoot = handoffTarget,
                ExpectedExeSha256 = exeHash
            };
            var waited = false;
            var started = false;
            string? applyMessage = null;
            bool? applySuccess = null;
            var applyCode = AutomaticUpdater.ExecuteApplyPlan(plan,
                _ => { waited = true; return true; },
                _ => started = true,
                (message, success) => { applyMessage = message; applySuccess = success; },
                Path.Combine(temp, "handoff-backup"));
            if (applyCode != 0 || !waited || !started || applySuccess != true ||
                applyMessage?.Contains("重新启动守护", StringComparison.Ordinal) != true)
                throw new InvalidOperationException("更新交接必须等待父进程、替换文件、恢复守护并记录成功结果。");

            File.WriteAllText(Path.Combine(handoffTarget, "release", "WorkBuddyAutoClaim.exe"), "old-again", Encoding.UTF8);
            if (AutomaticUpdater.ExecuteApplyPlan(plan, _ => false,
                    _ => throw new InvalidOperationException("旧进程未退出时不得启动其他守护。"),
                    (_, _) => { }, Path.Combine(temp, "handoff-timeout-backup")) != 3 ||
                File.ReadAllText(Path.Combine(handoffTarget, "release", "WorkBuddyAutoClaim.exe"), Encoding.UTF8) != "old-again")
                throw new InvalidOperationException("未完成旧守护交接时不得修改安装文件。");
            started = false;
            applySuccess = null;
            plan.ExpectedExeSha256 = new string('0', 64);
            var failedCode = AutomaticUpdater.ExecuteApplyPlan(plan, _ => true, _ => started = true,
                (_, success) => applySuccess = success, Path.Combine(temp, "handoff-failed-backup"));
            if (failedCode != 1 || !started || applySuccess != false ||
                File.ReadAllText(Path.Combine(handoffTarget, "release", "WorkBuddyAutoClaim.exe"), Encoding.UTF8) != "old-again")
                throw new InvalidOperationException("更新交接失败时必须回滚旧文件、恢复旧守护并记录失败结果。");

            string? combinedFailureMessage = null;
            var combinedFailure = AutomaticUpdater.ExecuteApplyPlan(plan, _ => true,
                _ => throw new InvalidOperationException("fixture restore failure"),
                (message, _) => combinedFailureMessage = message, Path.Combine(temp, "handoff-combined-backup"));
            if (combinedFailure != 5 ||
                combinedFailureMessage?.Contains("旧守护恢复失败", StringComparison.Ordinal) != true)
                throw new InvalidOperationException("替换与旧守护恢复同时失败时必须明确报告并返回独立退出码。");

            plan.ExpectedExeSha256 = exeHash;
            var starts = 0;
            var restartFailure = AutomaticUpdater.ExecuteApplyPlan(plan, _ => true,
                _ => { if (++starts == 1) throw new InvalidOperationException("fixture restart failure"); },
                (_, success) => applySuccess = success,
                Path.Combine(temp, "handoff-restart-backup"));
            if (restartFailure != 1 || starts != 2 || applySuccess != false ||
                File.ReadAllText(Path.Combine(handoffTarget, "release", "WorkBuddyAutoClaim.exe"), Encoding.UTF8) != "old-again")
                throw new InvalidOperationException("新版守护重启失败后必须恢复文件并启动旧版守护。");
            RunProcessTransaction(temp);

            var malicious = Path.Combine(temp, "malicious.zip");
            using (var archive = ZipFile.Open(malicious, ZipArchiveMode.Create))
                archive.CreateEntry("../escape.txt");
            var blocked = false;
            try { AutomaticUpdater.ExtractVerifiedPackage(malicious, Path.Combine(temp, "malicious-out")); }
            catch (InvalidDataException) { blocked = true; }
            if (!blocked) throw new InvalidOperationException("更新器必须拒绝 ZIP 路径穿越。");
        }
        finally { Directory.Delete(temp, recursive: true); }
    }

    private static void RunProcessTransaction(string temp)
    {
        var staged = Path.Combine(temp, "process-source");
        var target = Path.Combine(temp, "process-target");
        var stagedRelease = Directory.CreateDirectory(Path.Combine(staged, "release")).FullName;
        var targetRelease = Directory.CreateDirectory(Path.Combine(target, "release")).FullName;
        foreach (var file in Directory.GetFiles(AppContext.BaseDirectory))
        {
            var name = Path.GetFileName(file);
            if (name != "WorkBuddyAutoClaim.exe" && name != "WorkBuddyAutoClaim.dll" &&
                !name.EndsWith(".deps.json", StringComparison.Ordinal) &&
                !name.EndsWith(".runtimeconfig.json", StringComparison.Ordinal)) continue;
            File.Copy(file, Path.Combine(stagedRelease, name));
            File.Copy(file, Path.Combine(targetRelease, name));
        }
        var executable = Path.Combine(targetRelease, "WorkBuddyAutoClaim.exe");
        File.WriteAllText(Path.Combine(targetRelease, "update-test.fixture"), "");
        File.WriteAllText(Path.Combine(targetRelease, "config.json"), "preserve-me");
        File.WriteAllText(Path.Combine(staged, "README.md"), "new");
        var readme = Path.Combine(target, "README.md");
        File.WriteAllText(readme, "old");
        var plan = new UpdateApplyPlan
        {
            StagedRoot = staged, TargetRoot = target,
            ExpectedExeSha256 = Sha256(Path.Combine(stagedRelease, "WorkBuddyAutoClaim.exe"))
        };
        var elevated = AutomaticUpdater.CreateWorkerStartInfo(executable, "plan with spaces.json", true);
        var standard = AutomaticUpdater.CreateWorkerStartInfo(executable, "plan with spaces.json", false);
        if (!elevated.UseShellExecute || elevated.Verb != "runas" || standard.UseShellExecute || standard.Verb != "" ||
            !elevated.ArgumentList.SequenceEqual(new[] { "--apply-update", "plan with spaces.json" }))
            throw new InvalidOperationException("权限交接必须由一个更新器入口执行。");
        void Probe(string path, bool fail)
        {
            var marker = Path.Combine(targetRelease, "reject-start.fixture");
            if (fail) File.WriteAllText(marker, "");
            try
            {
                using var process = Process.Start(new ProcessStartInfo(path, "--update-offline-probe") { UseShellExecute = false })
                    ?? throw new InvalidOperationException("隔离探针启动失败。");
                if (!process.WaitForExit(5_000))
                {
                    process.Kill();
                    process.WaitForExit();
                    throw new TimeoutException("隔离探针超时。");
                }
                if (process.ExitCode != 0) throw new InvalidOperationException("隔离探针返回失败。");
            }
            finally { if (fail) File.Delete(marker); }
        }
        var starts = 0;
        if (AutomaticUpdater.ExecuteApplyPlan(plan, _ => true, path => Probe(path, ++starts == 1),
                (_, _) => { }, Path.Combine(temp, "process-rollback-backup")) != 1 ||
            starts != 2 || File.ReadAllText(readme) != "old")
            throw new InvalidOperationException("真实子进程启动失败后必须恢复旧版并重新启动。");
        if (AutomaticUpdater.ExecuteApplyPlan(plan, _ => true, path => Probe(path, false),
                (_, _) => { }, Path.Combine(temp, "process-success-backup")) != 0 || File.ReadAllText(readme) != "new")
            throw new InvalidOperationException("真实子进程确认就绪后应保留新版。");
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
