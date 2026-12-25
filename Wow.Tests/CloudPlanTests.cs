using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wow.Application.Accounts;
using Wow.Application.Scheduling;
using Wow.Cloud;
using Wow.Core.Accounts;
using Wow.Core.Configuration;
using Wow.Core.Diagnostics;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Core.Skills;
using Wow.Desktop.Accounts;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Paths;

namespace Wow.Tests;

internal static class CloudPlanTests
{
    public static async Task LocalModesAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-cloud-local-");
        try
        {
            var paths = new WowDataPaths(root.FullName);
            var id = Guid.NewGuid();
            var initial = new AccountProfile(id, "旧账号", "", null) { Automation = Settings(1).Automation };
            var profiles = new JsonAccountProfileStore(paths.Accounts);
            var schemes = new JsonAccountSchemeStore(paths.AccountSchemes);
            var routes = new JsonSharedRouteStore(paths.SharedRoutes);
            var filters = new JsonSharedMonsterFilters(paths.SharedMonsterFilters);
            profiles.Update(_ => [initial]);
            Check(!File.ReadAllText(paths.Accounts).Contains("CloudPlan", StringComparison.OrdinalIgnoreCase), "Legacy JSON shape changed.");
            filters.Save(filters.Load(), ["本地屏蔽"]);
            routes.Save(new SharedRoute("复活", 0, [], 44), null);
            routes.SaveMonsterKillPriorities("复活", [], ["本地优先"]);
            var setup = new AccountSetup(profiles, null!, new WindowsLoginPasswordProtector());

            using var cloud = Client(paths, "https://wow.example.test/", "local-does-not-use-the-network", new NoNetwork());
            var before = await AccountRunConfiguration.ResolveAsync(initial, cloud, routes, filters, NoOpAppLogger.Instance, default);
            Check(before.Automation.StationaryRadius == initial.Automation.StationaryRadius &&
                before.Automation.ReviveRoute.StationaryRadius == initial.Automation.ReviveRoute.StationaryRadius &&
                before.RevivePriorities.SequenceEqual(["本地优先"]),
                "Legacy local rules did not reach runtime.");
            var binding = cloud.Bind(Guid.NewGuid());
            setup.SaveCloudPlan(id, binding, null);
            var stored = profiles.Load().Single();
            Check(stored.CloudPlan == binding && stored.Automation.ReviveRoute.Points[0].X == 1,
                "Cloud toggle overwrote local settings.");
            Check(schemes.Load().Count == 0, "Cloud binding wrote into the local scheme library.");
            setup.SaveConfiguration(id, "", stored.Automation, schemes);
            stored = profiles.Load().Single();
            Check(stored.CloudPlan is null && stored.Automation.ReviveRoute.Points[0].X == 1, "Switch to local did not restore local values.");
            Check(!File.ReadAllText(paths.Accounts).Contains("CloudPlan", StringComparison.OrdinalIgnoreCase), "Local save retained a cloud binding.");
            Check(!Directory.Exists(Path.Combine(paths.Config, "cloud-cache")), "Local mode created a cloud cache.");
        }
        finally { root.Delete(recursive: true); }
    }

    public static void SchemaCompatibility()
    {
        var baseInfo = new CloudPlanInfo(Guid.NewGuid(), "方案", 1, 1, DateTimeOffset.UtcNow, "A");
        var legacy = new CloudPlanDocument(baseInfo, JsonSerializer.SerializeToElement(new { automation = new { } }));
        Check(CloudPlanSettings.Read(legacy).Automation.PathPointSpacing == 5, "Missing optional properties were not defaulted.");
        var legacyAvoidance = CloudPlanSettings.Read(legacy, forEditing: true);
        Check(legacyAvoidance.Automation.EffectiveMonsterAvoidance == MonsterAvoidanceSettings.Default &&
            !legacyAvoidance.ToJson().GetProperty("automation").TryGetProperty("monsterAvoidance", out _),
            "旧云端方案继承避怪默认值，未改动的方案无需新增避怪字段。");
        var customAvoidance = legacy with
        {
            Settings = JsonSerializer.SerializeToElement(new
            {
                automation = new { monsterAvoidance = new { dangerRadius = 26.5m, groupDistance = 19, groupHeightTolerance = -5 } }
            })
        };
        var readAvoidance = CloudPlanSettings.Read(customAvoidance, forEditing: true);
        var reopenedAvoidance = CloudPlanSettings.Read(legacy with { Settings = readAvoidance.ToJson() }, forEditing: true)
            .ToLocalAutomation().EffectiveMonsterAvoidance;
        Check(reopenedAvoidance is { DangerRadius: 26.5m, GroupDistance: 19, GroupHeightTolerance: 0, GroupRadius: 18 },
            "云端方案的自定义距离可以保存和读取，缺项使用旧默认值，越界配置规范化。");
        var withTargetNames = legacy with
        {
            Settings = JsonSerializer.SerializeToElement(new { automation = new { targetNames = new[] { "旧名单里的怪" } } })
        };
        var updated = CloudPlanSettings.Read(withTargetNames, forEditing: true).ToJson();
        Check(!updated.GetProperty("automation").TryGetProperty("targetNames", out _),
            "The retired allowlist should be accepted when editing old plans and omitted when saving.");
        var future = JsonNode.Parse(Settings(2).ToJson().GetRawText())!.AsObject();
        future["automation"]!["reviveRoute"]!["newOptionalNode"] = new JsonObject { ["enabled"] = true };
        var additive = new CloudPlanDocument(baseInfo, JsonSerializer.SerializeToElement(future));
        Check(CloudPlanSettings.Read(additive).Automation.ReviveRoute.Points[0].X == 2, "Safe additive fields broke reading.");
        Throws<InvalidDataException>(() => CloudPlanSettings.Read(additive, forEditing: true));
        var incompatible = additive with { Info = baseInfo with { SchemaVersion = 2 } };
        Throws<InvalidDataException>(() => CloudPlanSettings.Read(incompatible));
        var incomplete = additive with { Settings = JsonSerializer.SerializeToElement(new { }) };
        Throws<InvalidDataException>(() => CloudPlanSettings.Read(incomplete));
    }

    public static void WinFormsSource()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var windowThread = new Thread(() =>
        {
            try
            {
                DriveCloudForm();
                completion.SetResult();
            }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true };
        windowThread.SetApartmentState(ApartmentState.STA);
        windowThread.Start();
        completion.Task.WaitAsync(TimeSpan.FromSeconds(35)).GetAwaiter().GetResult();
    }

    private static void DriveCloudForm()
    {
        var root = Directory.CreateTempSubdirectory("wow-cloud-form-");
        try
        {
            var paths = new WowDataPaths(root.FullName);
            var accounts = new JsonAccountProfileStore(paths.Accounts);
            var schemeStore = new JsonAccountSchemeStore(paths.AccountSchemes);
            var account = new AccountProfile(Guid.NewGuid(), "本地角色", "", null)
            {
                SchemeName = "本地方案",
                Automation = Settings(8).Automation with
                {
                    Maintenance = new() { AuctionNpc = new(22, "拍卖师", 1) { CanAuction = true, Position = new(1, 2, 3) } }
                }
            };
            var radar = new CloudNavigationRadarStore(71139, [
                BuiltInRadarWalls.LocalOnly(new(0, 71139, [], [])),
                BuiltInRadarWalls.LocalOnly(new(1, 71139, [], []))
            ]);
            accounts.Update(_ => [account]);
            schemeStore.Update(_ => [new AccountScheme("本地方案", account.Automation)]);
            var setup = new AccountSetup(accounts, null!, new WindowsLoginPasswordProtector());
            var transport = new FormCloudEndpoint();
            using var client = Client(paths, "https://wow.example.test/", Server.TokenA, transport);
            using var form = new AccountSettingsForm(account, setup, schemeStore, cloud: client, radarMaps: radar)
            { Opacity = 0, ShowInTaskbar = false };
            form.Show();
            var local = Find<RadioButton>(form, "localConfigurationSource");
            var cloud = Find<RadioButton>(form, "cloudConfigurationSource");
            var saved = Find<ComboBox>(form, "savedAccountSchemes");
            var upload = Find<Button>(form, "uploadCloudScheme");
            var bind = Find<Button>(form, "saveAccountSettings");
            Check(local.Checked && !cloud.Checked && transport.Saved is null, "The source selector did not default to local.");
            WaitFor(() => saved.Items.Count == 1 && upload.Enabled);
            using (var timer = new System.Windows.Forms.Timer { Interval = 20 })
            {
                timer.Tick += (_, _) =>
                {
                    var prompt = form.OwnedForms.SingleOrDefault(dialog => dialog.Name == "cloudSchemeNameDialog");
                    if (prompt is null) return;
                    timer.Stop();
                    Find<Button>(prompt, "saveAccountEdit").PerformClick();
                };
                timer.Start();
                upload.PerformClick();
                WaitFor(() => transport.Saved is not null && bind.Enabled);
            }
            Check(local.Checked && accounts.Load().Single().CloudPlan is null, "Uploading changed the selected source.");
            var uploaded = transport.Saved ?? throw new InvalidOperationException("The upload was not committed.");
            Check(CloudPlanSettings.Read(uploaded).Automation.CleanupRoute.Points[0].X == 8, "Upload omitted route data.");
            var maps = CloudPlanSettings.Read(uploaded).RadarMaps;
            Check(maps.Length == 2 && maps[0].RemovedBuiltInWalls?.Length > 0 && maps[1].RemovedBuiltInDoors?.Length > 0,
                "Upload omitted removed wall or auction map door overrides.");
            cloud.Checked = true;
            var choices = Find<ComboBox>(form, "cloudAccountSchemes");
            WaitFor(() => choices.Items.Count == 1 && bind.Enabled);
            choices.SelectedIndex = 0;
            using (var timer = new System.Windows.Forms.Timer { Interval = 20 })
            {
                var changed = false;
                var editingTime = Stopwatch.StartNew();
                string? editorFailure = null;
                var editorShown = false;
                timer.Tick += (_, _) =>
                {
                    var editor = System.Windows.Forms.Application.OpenForms["cloudSchemeEditor"] as AccountSettingsForm;
                    if (editor is null) return;
                    editorShown = true;
                    if (editingTime.Elapsed > TimeSpan.FromSeconds(6))
                    {
                        editorFailure = Find<Label>(editor, "accountSettingsStatus").Text;
                        timer.Stop();
                        editor.Dispose();
                        return;
                    }
                    editor.Opacity = 0;
                    var save = Find<Button>(editor, "saveAccountSettings");
                    if (!changed && editor.Visible && save.CanSelect)
                    {
                        changed = true;
                        Find<NumericUpDown>(editor, "stationaryRadius").Value = 58;
                        save.PerformClick();
                    }
                    else if (editor.HasSaved && save.Enabled)
                    {
                        timer.Stop();
                        editor.Close();
                    }
                };
                timer.Start();
                var edit = Find<Button>(form, "editCloudScheme");
                var clickObserved = false;
                edit.Click += (_, _) => clickObserved = true;
                Check(edit.CanSelect, $"Cloud edit button cannot be selected ({edit.Visible}, {edit.Enabled}).");
                edit.PerformClick();
                WaitFor(() => editorFailure is not null || transport.Saved?.Info.Revision == 2 && bind.Enabled,
                    () => $"{Find<Label>(form, "accountSettingsStatus").Text}; click={clickObserved}, " +
                        $"reads={transport.PlanReads}, shown={editorShown}, changed={changed}, revision={transport.Saved?.Info.Revision}, enabled={bind.Enabled}",
                    TimeSpan.FromSeconds(12));
                Check(editorFailure is null, $"Cloud editor could not save: {editorFailure}");
            }
            Check(CloudPlanSettings.Read(transport.Saved!).Automation.StationaryRadius == 58 &&
                schemeStore.Load().Single().Settings.StationaryRadius == 30, "Cloud editing wrote into the local scheme.");
            bind.PerformClick();
            WaitFor(() => bind.Enabled && accounts.Load().Single().CloudPlan?.Id == uploaded.Info.Id);
            local.Checked = true;
            bind.PerformClick();
            WaitFor(() => bind.Enabled && accounts.Load().Single().CloudPlan is null);
            Check(accounts.Load().Single().Automation.HuntRoute.Points[0].X == 8, "Local settings did not survive the source changes.");
            form.Close();
        }
        finally { root.Delete(recursive: true); }

        static T Find<T>(Form form, string name) where T : Control => (T)form.Controls.Find(name, true).Single();
        static void WaitFor(Func<bool> ready, Func<string>? diagnosis = null, TimeSpan? timeout = null)
        {
            var time = Stopwatch.StartNew();
            while (!ready() && time.Elapsed < (timeout ?? TimeSpan.FromSeconds(4)))
            {
                System.Windows.Forms.Application.DoEvents();
                Thread.Sleep(1);
            }
            Check(ready(), "Cloud UI did not reach the expected state. " + diagnosis?.Invoke());
        }
    }

    public static async Task TwoClientsAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-cloud-integration-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var token = timeout.Token;
            var storePath = Path.Combine(root.FullName, "cloud.db");
            using var server = await Server.StartAsync(storePath, null, token);
            var pathsA = new WowDataPaths(Path.Combine(root.FullName, "computer-a"));
            var pathsB = new WowDataPaths(Path.Combine(root.FullName, "computer-b"));
            using var a = Client(pathsA, server.Url, Server.TokenA);
            using var b = Client(pathsB, server.Url, Server.TokenB);
            var planId = Guid.NewGuid();
            var binding = a.Bind(planId);
            var saved = await a.SaveAsync(planId, 0, "共享挂机", Settings(1), token);
            Check(saved.Info.Revision == 1 && saved.Info.UpdatedBy == "A", "Client A did not publish v1.");
            Check((await b.ListAsync(token)).Single().Id == planId, "Client B did not discover A's plan.");
            await ThrowsAsync<CloudPlanConflict>(() => b.SaveAsync(Guid.NewGuid(), 0, "共享挂机", Settings(8), token));
            var bLoaded = await b.LoadAsync(b.Bind(planId), allowCache: false, token);
            var content = CloudPlanSettings.Read(bLoaded.Document, forEditing: true);
            Check(content.Automation.CleanupRoute.CleanupNpc?.EntryId == 55 &&
                content.Automation.Skills.Opening[0].SpellId == 101 &&
                content.Automation.Obstacle.Segments.Count == 1 && content.ManagerDefaults?.LogRetentionHours == 18 &&
                content.Schedule?.OnlineStart == "08:00" &&
                content.Schedule.AdditionalWindows is [{ Start: "23:00", End: "02:00" }] &&
                content.RadarMaps.Single().Walls.Length == 1,
                "A complete settings package did not round trip.");

            var routes = new JsonSharedRouteStore(pathsA.SharedRoutes);
            var filters = new JsonSharedMonsterFilters(pathsA.SharedMonsterFilters);
            filters.Save(filters.Load(), ["本地屏蔽"]);
            var account = new AccountProfile(Guid.NewGuid(), "A", "本地身份", null)
            { CloudPlan = binding, Automation = Settings(99).Automation.WithLists(new() { Keep = ["共享保留"] }) };
            var logger = new InMemoryAppLogger();
            var first = await AccountRunConfiguration.ResolveAsync(account, a, routes, filters, logger, token);
            Check(first.Automation.Maintenance.BagFilter.Keep.SequenceEqual(["共享保留"]),
                "A cloud plan replaced the local shared bag lists.");
            Check(first.Automation.HuntRoute.Points[0].X == 1 && first.ExcludedMonsters.SequenceEqual(["云端屏蔽"]),
                "Worker resolver mixed local content into the cloud plan.");

            var second = await b.SaveAsync(planId, bLoaded.Document.Info.Revision, "共享挂机", Settings(2), token);
            await ThrowsAsync<CloudPlanConflict>(() => a.SaveAsync(planId, 1, "共享挂机", Settings(3), token));
            var fresh = await AccountRunConfiguration.ResolveAsync(account, a, routes, filters, logger, token);
            Check(second.Info.UpdatedBy == "B" && fresh.Automation.HuntRoute.Points[0].X == 2 &&
                fresh.Automation.Skills.Opening[0].SpellId == 102 && first.Automation.HuntRoute.Points[0].X == 1,
                "Latest complete revision did not reach the next run or changed the prior run.");

            var draft = new CloudPlanDocument(second.Info, Settings(9).ToJson());
            await a.SaveDraftAsync(draft);
            Check(CloudPlanSettings.Read((await a.ReadDraftAsync(binding))!).Automation.HuntRoute.Points[0].X == 9 &&
                (await a.LoadAsync(binding, false, token)).Settings.Automation.HuntRoute.Points[0].X == 2,
                "Saving a local draft changed the published plan.");
            await a.ClearDraftAsync(draft);
            Check(await a.ReadDraftAsync(binding) is null, "Saved draft did not clear.");

            var history = await b.HistoryAsync(planId, token);
            Check(history.Select(item => item.Revision).SequenceEqual([2L, 1L]), "Revision history is incomplete.");
            var previous = await b.GetRevisionAsync(planId, 1, token);
            var restored = await b.RestoreAsync(second, previous, token);
            Check(restored.Info.Revision == 3 && CloudPlanSettings.Read(restored).Automation.HuntRoute.Points[0].X == 1,
                "Restoring a historical plan did not create a new current revision.");

            using var wrongToken = Client(pathsA, server.Url, "invalid-test-token-should-not-use-cache");
            await ThrowsAsync<UnauthorizedAccessException>(() => wrongToken.LoadAsync(binding, true, token));

            using var direct = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(server.Url) };
            using (var unauthorized = await direct.GetAsync(CloudPlanProtocol.Path, token))
                Check(unauthorized.StatusCode == HttpStatusCode.Unauthorized, "Unauthenticated access succeeded.");
            direct.DefaultRequestHeaders.Authorization = new("Bearer", Server.TokenA);
            var idempotent = new CloudPlanWrite(Guid.NewGuid(), 3, "共享挂机", 1, Settings(4).ToJson());
            var relativePath = $"{CloudPlanProtocol.Path}/{planId:D}";
            using var put1 = await direct.PutAsJsonAsync(relativePath, idempotent, token);
            using var put2 = await direct.PutAsJsonAsync(relativePath, idempotent, token);
            var response1 = await put1.Content.ReadFromJsonAsync<CloudPlanDocument>(cancellationToken: token);
            var response2 = await put2.Content.ReadFromJsonAsync<CloudPlanDocument>(cancellationToken: token);
            Check(put1.IsSuccessStatusCode && put2.IsSuccessStatusCode && response1!.Info.Revision == 4 && response1.Info == response2!.Info,
                "Repeating a committed operation wrote a second revision.");
            var competing = await a.SaveAsync(Guid.NewGuid(), 0, "客户端并发提交", Settings(1), token);
            var outcomes = await Task.WhenAll(Compete(a), Compete(b));
            Check(outcomes.Count(committed => committed) == 1 &&
                (await a.HistoryAsync(competing.Info.Id, token)).Length == 2,
                "Two simultaneous writes committed from the same base revision.");
            _ = await a.LoadAsync(binding, false, token);
            await server.StopAsync(token);
            using (var restart = await Server.StartAsync(storePath, new Uri(server.Url).Port, token))
            {
                var durable = await b.LoadAsync(b.Bind(planId), false, token);
                Check(durable.Document.Info.Revision == 4 && durable.Settings.Automation.HuntRoute.Points[0].X == 4,
                    "The committed revision disappeared across a server restart.");
                await restart.StopAsync(token);
            }

            var offline = await a.LoadAsync(binding, true, token);
            Check(offline.FromCache && offline.Document.Info.Revision == 4 && offline.DownloadedAt != default,
                "An offline client did not get its last complete sync.");
            var cachedList = await a.ListForSelectionAsync(binding);
            Check(cachedList.FromCache && cachedList.Plans.Single().Revision == 4, "The offline selector lost the bound plan.");
            using var neverSynced = Client(new WowDataPaths(Path.Combine(root.FullName, "fresh")), server.Url, Server.TokenA);
            await ThrowsAsync<IOException>(() => neverSynced.LoadAsync(binding, true, token));
            var offlineConfig = await AccountRunConfiguration.ResolveAsync(account, a, routes, filters, logger, token);
            Check(offlineConfig.Automation.HuntRoute.Points[0].X == 4,
                "An offline worker replaced its cloud cache with a local scheme.");

            async Task<bool> Compete(CloudPlanClient client)
            {
                try
                {
                    await client.SaveAsync(competing.Info.Id, 1, competing.Info.Name, Settings(2), token);
                    return true;
                }
                catch (CloudPlanConflict) { return false; }
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static CloudPlanSettings Settings(int value) => new()
    {
        Automation = new()
        {
            AutoHuntEnabled = true,
            ReviveRoute = new() { Name = "复活", MapId = 0, Points = [new(value, 2, 3)] },
            HuntRoute = new() { Name = "打怪", MapId = 0, Points = [new(value, 3, 4)] },
            CleanupRoute = new() { Name = "清包", MapId = 0, Points = [new(value, 4, 5)], CleanupNpc = new(55, "商人", 0) },
            Skills = new() { Enabled = true, OpeningEnabled = true, Opening = [new((uint)(100 + value), "起手")] },
            Obstacle = new() { Enabled = true, Segments = [new(1, 2, 3, 4)] }
        },
        ExcludedMonsters = ["云端屏蔽"],
        RevivePriorities = ["云端优先"],
        Schedule = new DailyScheduleSettings { OnlineEnabled = true, AdditionalWindows = [new("23:00", "02:00")] },
        EnableFileLogging = true,
        ManagerDefaults = new ManagerSettings { LogRetentionHours = 18 },
        RadarMaps = [new(0, 1, [new RadarWall(new(1, 2, 3), new(4, 5, 6))], [], Guid.NewGuid())]
    };

    private static CloudPlanClient Client(WowDataPaths paths, string url, string secret, HttpMessageHandler? handler = null) =>
        new(paths, new WowServiceEnvironment(key => key == "WOWWOW_CLOUD_URL" ? url : secret), handler);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Local mode attempted to access the cloud.");
    }

    private sealed class FormCloudEndpoint : HttpMessageHandler
    {
        public CloudPlanDocument? Saved { get; private set; }
        public int PlanReads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.Segments.Length > 4) PlanReads++;
            if (request.Method == HttpMethod.Put)
            {
                var draft = (await request.Content!.ReadFromJsonAsync<CloudPlanWrite>(cancellationToken: cancellationToken))!;
                var id = Guid.Parse(request.RequestUri!.Segments[^1]);
                Saved = new(new(id, draft.Name, draft.ExpectedRevision + 1, draft.SchemaVersion, DateTimeOffset.UtcNow, "UI"), draft.Settings);
            }
            object response = request.RequestUri!.AbsolutePath == "/" + CloudPlanProtocol.Path
                ? Saved is { } plan ? new[] { plan.Info } : Array.Empty<CloudPlanInfo>()
                : Saved!;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
        }
    }

    private sealed class Server(Process process, string url) : IDisposable
    {
        public const string TokenA = "test-a-3d606f4508152c22fcea2ffbc8b40c44";
        public const string TokenB = "test-b-803c19c01910cabdb076d8bb02693fa8";
        public string Url { get; } = url.EndsWith('/') ? url : url + "/";

        public static async Task<Server> StartAsync(string database, int? port, CancellationToken token)
        {
            var bin = new DirectoryInfo(AppContext.BaseDirectory);
            var root = bin;
            while (!File.Exists(Path.Combine(root.FullName, "WOWwow.sln")))
                root = root.Parent ?? throw new InvalidOperationException("Could not locate the cloud server project.");
            var backend = bin.Parent!.Name == "Wow.Tests"
                ? Path.Combine(bin.Parent.Parent!.FullName, "Wow.Cloud.Server", bin.Name, "Wow.Cloud.Server.exe")
                : Path.Combine(root.FullName, "Wow.Cloud.Server", "bin", bin.Parent.Name, "net10.0", "Wow.Cloud.Server.exe");
            var start = new ProcessStartInfo(backend)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port ?? 0}";
            start.Environment["Cloud__AllowLoopbackHttp"] = "true";
            start.Environment["Cloud__Database"] = database;
            start.Environment["Cloud__Clients__A"] = TokenA;
            start.Environment["Cloud__Clients__B"] = TokenB;
            start.Environment["Logging__LogLevel__Default"] = "Information";
            var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var error = new System.Text.StringBuilder();
            var loggingFailure = false;
            var process = new Process { StartInfo = start, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, item) =>
            {
                const string prefix = "Now listening on: ";
                var line = item.Data?.Trim();
                if (line?.StartsWith(prefix, StringComparison.Ordinal) == true) ready.TrySetResult(line[prefix.Length..]);
                if (line?.StartsWith("fail:", StringComparison.Ordinal) == true) loggingFailure = true;
                if (line?.StartsWith("info:", StringComparison.Ordinal) == true) loggingFailure = false;
                if (loggingFailure) Console.Error.WriteLine(item.Data);
            };
            process.ErrorDataReceived += (_, item) =>
            {
                if (item.Data is not null) lock (error) error.AppendLine(item.Data);
            };
            process.Exited += (_, _) =>
            {
                lock (error) ready.TrySetException(new InvalidOperationException("Cloud server stopped during startup. " + error));
            };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            try { return new(process, await ready.Task.WaitAsync(token)); }
            catch
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                process.WaitForExit();
                process.Dispose();
                throw;
            }
        }

        public async Task StopAsync(CancellationToken token)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(token);
        }

        public void Dispose()
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit();
            process.Dispose();
        }
    }
}
