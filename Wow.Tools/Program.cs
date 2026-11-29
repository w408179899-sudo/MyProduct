using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hardware.KmBox;
using Wow.Application.Scheduling;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Licensing;
using Wow.Infrastructure.Input;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
try
{
    if (args is ["license-key", var directory])
    {
        var root = Directory.CreateDirectory(directory).FullName;
        var privateKey = Path.Combine(root, "license-private.pem");
        var publicKey = Path.Combine(root, "license-public.pem");
        if (File.Exists(privateKey) || File.Exists(publicKey))
            throw new IOException("授权密钥文件已存在。");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        WriteNew(privateKey, key.ExportPkcs8PrivateKeyPem());
        try { WriteNew(publicKey, key.ExportSubjectPublicKeyInfoPem()); }
        catch { File.Delete(privateKey); throw; }
        Console.WriteLine(publicKey);
        return 0;
    }
    if (args is ["license-grant", var product, var device, var keyPath, var grant])
    {
        SignedOwnerLicenseGrantProvider.Issue(grant, keyPath, product, device);
        return 0;
    }
    if (args is ["device-id", var productId])
    {
        var hash = new WindowsDeviceIdentityProvider(productId).GetDeviceHash();
        if (!hash.Success) throw new InvalidOperationException(hash.Error);
        Console.WriteLine(hash.Value);
        return 0;
    }
    if (args is ["kmbox-probe", var configPath])
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var loaded = await new JsonKmBoxNetDeviceConfigStore(configPath).LoadAsync(deadline.Token);
        if (!loaded.Success || loaded.Value is null) throw new InvalidDataException(loaded.Error);
        var config = loaded.Value;
        var options = new KmBoxOptions { IpAddress = config.IpAddress, Port = config.Port, Mac = config.Mac };
        var connected = await KmBoxNetDevice.ProbeConnectionAsync(options, deadline.Token);
        Console.WriteLine(connected ? "KMBox 握手成功。" : "KMBox 握手失败。");
        return connected ? 0 : 1;
    }
    if (args is ["kmbox-diagnose", var diagnosticConfig, var diagnosticPlan])
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var loaded = await new JsonKmBoxNetDeviceConfigStore(diagnosticConfig).LoadAsync(deadline.Token);
        if (!loaded.Success || loaded.Value is not { } config) throw new InvalidDataException(loaded.Error);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        json.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        var plan = JsonSerializer.Deserialize<KmBoxDiagnosticPlan>(
            await File.ReadAllTextAsync(diagnosticPlan, deadline.Token), json)
            ?? throw new InvalidDataException("KMBox 诊断计划为空。");
        using var diagnosticDevice = new KmBoxNetDevice(new KmBoxOptions { IpAddress = config.IpAddress, Port = config.Port, Mac = config.Mac });
        await KmBoxDiagnostics.RunAsync(diagnosticDevice, plan, () => System.Windows.Forms.Cursor.Position,
            sample => Console.WriteLine(JsonSerializer.Serialize(sample, json)), deadline.Token);
        return 0;
    }
    if (args is ["migrate-kmbox", var original, var destination])
    {
        if (!File.Exists(original)) throw new FileNotFoundException("找不到 KMBox 源配置。", original);
        var read = await new JsonKmBoxNetDeviceConfigStore(original).LoadAsync(cancellation.Token);
        if (!read.Success || read.Value is null) throw new InvalidDataException(read.Error);
        if (Path.GetFullPath(original).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请为迁移结果指定独立文件。");
        var saved = await new JsonKmBoxNetDeviceConfigStore(destination).SaveAsync(read.Value, cancellation.Token);
        if (!saved.Success) throw new InvalidOperationException(saved.Error);
        return 0;
    }
    if (args is ["schedule-next", var scheduleFile])
    {
        var settings = JsonSerializer.Deserialize<DailyScheduleSettings>(
            await File.ReadAllTextAsync(scheduleFile, cancellation.Token), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?.Normalize() ?? throw new InvalidDataException("调度配置为空。");
        var now = DateTimeOffset.UtcNow;
        var window = settings.OnlineEnabled ? DailySchedule.Window(settings, now) : ((bool Online, DateTimeOffset Boundary)?)null;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Online = window?.Online, Boundary = window?.Boundary, Resume = DailySchedule.NextResume(settings, now)
        }));
        return 0;
    }
    Console.Error.WriteLine("""
        license-key <密钥目录>
        device-id <PackageId>
        license-grant <PackageId> <设备摘要> <签发私钥> <新授权文件>
        kmbox-probe <配置文件>
        kmbox-diagnose <配置文件> <诊断计划 JSON>
        migrate-kmbox <源配置> <目标配置>
        schedule-next <每日调度配置>
        """);
    return 2;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static void WriteNew(string path, string content)
{
    using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    using var writer = new StreamWriter(file);
    writer.Write(content);
}
