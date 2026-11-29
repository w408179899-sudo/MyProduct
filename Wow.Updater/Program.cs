using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Wow.Updater;

try
{
    if (args is ["--status", var rootForStatus])
    {
        var statusStorage = new UpdateStorage(rootForStatus);
        RequireClient(statusStorage);
        var status = UpdateClient.GetStatus(rootForStatus, ClientAssemblyVersion(statusStorage));
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(status));
        return 0;
    }
    if (args is ["--create-key", var keyDirectory])
    {
        Directory.CreateDirectory(keyDirectory);
        var privatePath = UpdateStorage.Under(keyDirectory, "update-private.pem");
        var publicPath = UpdateStorage.Under(keyDirectory, "update-public.pem");
        if (File.Exists(privatePath) || File.Exists(publicPath))
            throw new IOException("指定目录已存在更新密钥。");
        using var key = RSA.Create(3072);
        WriteNew(privatePath, key.ExportPkcs8PrivateKeyPem());
        try { WriteNew(publicPath, key.ExportSubjectPublicKeyInfoPem()); }
        catch { File.Delete(privatePath); throw; }
        Console.WriteLine("更新密钥已生成。发布时用私钥签名，客户包仅使用公钥。");
        return 0;
    }
    if (args is ["--configure-feed", var client, var manifestUrl, var publicKey])
    {
        var uri = UpdateProtocol.RequireHttps(manifestUrl);
        var storage = new UpdateStorage(client);
        RequireClient(storage);
        using var key = RSA.Create();
        key.ImportFromPem(File.ReadAllText(publicKey));
        if (key.KeySize < 2048)
            throw new InvalidDataException("更新公钥需要至少 2048 位。");
        WriteNew(storage.FeedPath, System.Text.Encoding.UTF8.GetString(
            UpdateProtocol.Serialize(new UpdateFeedSettings(uri.AbsoluteUri, key.ExportSubjectPublicKeyInfoPem()))));
        Console.WriteLine("更新地址和公钥已配置。");
        return 0;
    }
    if (args is ["--package", var runtime, var output, var version, var commit, var privateKey])
    {
        var assemblyVersion = System.Reflection.AssemblyName.GetAssemblyName(
            UpdateStorage.Under(runtime, ProductConfiguration.Load(runtime).ClientAssembly)).Version;
        if (assemblyVersion != UpdateProtocol.ReadVersion(version))
            throw new InvalidDataException("打包版本号须与构建时的程序版本号一致。");
        UpdatePackage.Build(runtime, output, version, commit, privateKey);
        Console.WriteLine("已生成签名清单 latest.json 和更新 ZIP。");
        return 0;
    }
    if (args.Length == 0)
        return RunInstall(new UpdateStorage(AppContext.BaseDirectory), null, null);
    if (args is ["--install", var root, var job, var baseline, var pidText, var ticksText] &&
        int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) &&
        long.TryParse(ticksText, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
    {
        var storage = new UpdateStorage(root);
        if (!storage.Root.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("更新器和客户端必须在同一个目录。");
        WaitForManager(pid, ticks);
        return RunInstall(storage, job, baseline);
    }
    Console.Error.WriteLine("用法：--status <客户端目录> 查询本地状态，无参数恢复，或使用 --create-key、--configure-feed、--package 发布工具。");
    return 2;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static void WriteNew(string path, string text)
{
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
    using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    using var writer = new StreamWriter(file);
    writer.Write(text);
}

static void RequireClient(UpdateStorage storage)
{
    if (!File.Exists(UpdateStorage.Under(storage.Root, storage.Product.ClientExecutable)))
        throw new InvalidOperationException("请指定客户端所在目录。");
}

static string ClientAssemblyVersion(UpdateStorage storage) =>
    System.Reflection.AssemblyName.GetAssemblyName(UpdateStorage.Under(storage.Root, storage.Product.ClientAssembly))
        .Version?.ToString() ?? throw new InvalidDataException("无法读取程序版本。");

static void WaitForManager(int pid, long ticks)
{
    Process manager;
    try { manager = Process.GetProcessById(pid); }
    catch (ArgumentException) { return; }
    using (manager)
    {
        if (manager.HasExited)
            return;
        DateTime start;
        try { start = manager.StartTime.ToUniversalTime(); }
        catch (InvalidOperationException) when (manager.HasExited) { return; }
        catch (System.ComponentModel.Win32Exception) when (manager.HasExited) { return; }
        if (start.Ticks == ticks && !manager.WaitForExit(45000))
            throw new TimeoutException("主界面还没有退出。请关闭后重新点击更新。");
    }
}

static bool HasRunningClient(UpdateStorage storage)
{
    var executable = UpdateStorage.Under(storage.Root, storage.Product.ClientExecutable);
    var processes = Process.GetProcessesByName(storage.Product.ClientProcessName);
    try
    {
        foreach (var process in processes)
        {
            try
            {
                if (!process.HasExited && string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch (InvalidOperationException) when (process.HasExited) { }
            catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
        }
        return false;
    }
    finally { foreach (var process in processes) process.Dispose(); }
}

static int RunInstall(UpdateStorage storage, string? job, string? baseline)
{
    if (job is not null || !File.Exists(storage.PendingPath))
        RequireClient(storage);
    using var mutex = new Mutex(false, UpdateProtocol.MutexName(storage.Root));
    if (!UpdateStorage.TryEnter(mutex))
        throw new InvalidOperationException("已有更新器正在运行。");

    var canReopen = false;
    var exitCode = 0;
    try
    {
        if (HasRunningClient(storage))
            throw new InvalidOperationException("客户端或后台进程尚未退出，请先正常关闭。");
        canReopen = job is not null || File.Exists(storage.PendingPath);
        if (job is null)
        {
            if (!UpdateInstaller.Rollback(storage))
            {
                Console.WriteLine("当前没有需要恢复的更新。");
                return 0;
            }
            Report(storage, "已恢复到更新前的版本。");
        }
        else
        {
            Console.WriteLine("正在安装更新，程序将在检查通过后重新打开…");
            var manifest = UpdateInstaller.Apply(storage, job, baseline!, id => Probe(storage, id));
            Report(storage, $"已更新到 {manifest.Version}。");
        }
    }
    catch (Exception error)
    {
        exitCode = 1;
        Console.Error.WriteLine(error.Message);
        if (File.Exists(storage.PendingPath))
            canReopen = false;
        else if (job is not null)
            storage.DeleteJob(job);
        Report(storage, canReopen ? "更新未完成，已保留上一版。" + error.Message : "更新未完成。" + error.Message);
    }
    finally { mutex.ReleaseMutex(); }

    if (canReopen && !HasRunningClient(storage))
    {
        using var manager = Process.Start(ManagerStart(storage));
    }
    return exitCode;
}

static bool Probe(UpdateStorage storage, string id)
{
    var start = ManagerStart(storage);
    start.CreateNoWindow = true;
    start.WindowStyle = ProcessWindowStyle.Hidden;
    start.ArgumentList.Add("--update-probe");
    start.ArgumentList.Add(id);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动新版检查。");
    if (process.WaitForExit(20000))
        return process.ExitCode == 0;
    process.Kill();
    process.WaitForExit(5000);
    return false;
}

static ProcessStartInfo ManagerStart(UpdateStorage storage) =>
    new(UpdateStorage.Under(storage.Root, storage.Product.ClientExecutable))
    {
        WorkingDirectory = storage.Root,
        UseShellExecute = false
    };

static void Report(UpdateStorage storage, string message)
{
    Console.WriteLine(message);
    try { UpdateStorage.Write(storage.ResultPath, UpdateProtocol.Serialize(new UpdateResult(message))); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
}
