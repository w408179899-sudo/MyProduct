using Hardware.Dma;
using System.Text.Json;
using Wow.Application.Accounts;
using Wow.Application.Hardware;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Localization;
using Wow.Core.Skills;
using Wow.Desktop.Accounts;
using Wow.Desktop.Hardware;
using Wow.Desktop.Shared;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Diagnostics;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Licensing;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Processes;
using Wow.Infrastructure.Vmm;
using Wow.Infrastructure.WorkerProcesses;
using Wow.Updater;

namespace Wow;

internal static class Program
{
    private static long VerifyGuidedComparison(CombatStep step)
    {
        // Isolated in-memory self-test. No encounter or credit enters a role profile.
        const string kit="check-gear", scope=kit+".13";
        var policy=new CombatEvolution(1);
        var model=new CombatSequenceModel();
        for (int i=0;i<9;i++)
        {
            var observation=policy.Choose("sequence",scope+".n3.p2.h"+i+".m2.e1.s1757",
                "1757",["1757","6760"],false,true);
            policy.Observe(observation,2500,false,true);
            model.Learn(kit,[step with {Health=160},
                step with {OffsetMs=500,Tick=491,Points=3,Health=100},
                step with {OffsetMs=3300,Tick=3291,Points=4,Health=45,SpellId=6760}],3800);
        }
        var discovery=model.Discover(kit,[1757],100,287,55,3,1757,6760);
        var arm=policy.Choose("sequence",scope+".n3.p3.h3.m2.e1.s1757","1757",["1757","6760"],
            true,true,discover:discovery.Eligible);
        policy.Observe(arm,2100,false,true);
        var recovered=CombatEvolution.Restore(policy.Save());
        var trace=new CombatSequenceTrace {Discovery=discovery};
        var encoded=JsonSerializer.SerializeToUtf8Bytes(trace);
        if (arm is not {Guided:true,SharedCredits:9,Trial:true,Selected:"6760"} ||
            recovered is not {LoadFailed:false,Trials:1} || recovered.ReadyToExplore(scope,"1757","6760") ||
            JsonSerializer.Deserialize<CombatSequenceTrace>(encoded)?.Discovery is not
                {Eligible:true,LocalBuilders:9,Followups:9})
            throw new InvalidDataException("Guided trial or credit restoration failed.");
        return recovered.Trials;
    }

    // The release pipeline runs the actual apphost without a game, account, database or trainer.
    private static int VerifyCombatModel()
    {
        using var output = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false));
        try
        {
            var model = RogueLearningModel.Load();
            var state = new RogueObservation(36, 287, 55, 2, 1757, 6760);
            var prediction = model.Predict(state);
            if (model.Samples <= 0 || !(prediction.BuildMs > 0 && prediction.FinishMs > 0))
                throw new InvalidDataException("Embedded model must predict both configured rogue actions.");
            var step = new CombatStep(10, 1, 36, 287, 55, 2, 1757, 6760, 1757, 0, 1757, "Build", "confirmed")
                { Candidates = [1757, 6760] };
            var encoded = JsonSerializer.SerializeToUtf8Bytes(new[] { step });
            using var payload = JsonDocument.Parse(encoded);
            if (payload.RootElement[0].GetProperty("SpellId").GetUInt32() != step.SpellId ||
                JsonSerializer.Deserialize<CombatStep[]>(encoded) is not { } steps ||
                RogueLearningModel.TrainingRows(steps, 250).Count() != 1)
                throw new InvalidDataException("Combat learning record failed round trip.");
            var evolution = new CombatEvolution(42);
            var choice = evolution.Choose("melee", "self-check", "build", ["build","finish"], false, true);
            var timeline = new BattleTimeline { Actions = { new(choice, 10, 1, 36, 2, 55, 1.5) { Result = "confirmed" } } };
            var seed = CombatSequenceModel.LoadSeed();
            var personal = new CombatSequenceModel();
            var second = step with { OffsetMs = 250, Tick = 241, Health = 21, Points = 3, SpellId = 6760 };
            if (personal.Learn("self", [step, second], 650) != 2)
                throw new InvalidDataException("Sequence update failed.");
            var ranking = personal.Rank("self", [1757], 21, 287, 55, 3, [1757,6760]);
            timeline.Sequences.Add(new() { Prefix = [1757], Baseline = 1757, Suggested = 6760,
                Selected = 1757, Actual = 1757, Estimates = ranking });
            var recovered = JsonSerializer.Deserialize<BattleTimeline>(JsonSerializer.SerializeToUtf8Bytes(timeline));
            evolution.Observe(choice, 240, false, true);
            var checkpoint = new CombatProgress { Battles = 1, Sequences = personal }.Save(evolution);
            var progress = CombatProgress.Read(checkpoint);
            var restored = CombatEvolution.Restore(progress.Policy);
            if (progress.Sequences?.Samples != 2 || recovered?.Sequences is not
                [{ Prefix:[1757], Estimates:[{ SpellId:6760, MatchedDepth:1, ExpectedMs:400 }, _] }])
                throw new InvalidDataException("Sequence ranking or checkpoint failed self-check.");
            if (recovered?.Actions is not [{ Choice.Selected: "build", Result: "confirmed" }] ||
                restored.LoadFailed || restored.Samples != 1 ||
                !CombatEvolution.Restore([255, 255, 255]).LoadFailed)
                throw new InvalidDataException("Online combat model or timeline failed self-check.");
            using var resource = typeof(RogueLearningModel).Assembly.GetManifestResourceStream(RogueLearningModel.ResourceName)
                ?? throw new InvalidDataException("Missing embedded rogue model.");
            using var sequences = typeof(CombatSequenceModel).Assembly.GetManifestResourceStream(CombatSequenceModel.Resource)
                ?? throw new InvalidDataException("Missing embedded sequences.");
            var shadow = HuntLossModel.Embedded;
            var exits = HuntLossModel.ExitModel;
            var retreat = HuntLossModel.RetreatModel;
            var targets = HuntLossModel.TargetModel;
            var pressure = HuntLossModel.PressurePredictor;
            var pull = HuntLossModel.PullPredictor;
            var shift = HuntLossModel.ShiftPredictor;
            var routeLoss=HuntLossModel.RouteLossModel;
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntRouteLoss.json") && routeLoss==null)
                throw new InvalidDataException("Invalid route loss model");
            var clearance=HuntLossModel.ClearanceModel;
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntClearance.json") && clearance==null)
                throw new InvalidDataException("Invalid patrol clearance model");
            var patrol=HuntLossModel.PatrolModel;
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntPatrol.json") && patrol==null)
                throw new InvalidDataException("Invalid patrol model");
            var area=HuntLossModel.AreaModel;
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntArea.json") && area==null)
                throw new InvalidDataException("Invalid area model");
            var cycle=HuntLossModel.CycleModel;
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntCycle.json") && cycle==null)
                throw new InvalidDataException("Invalid cycle model");
            var switchRisk = HuntLossModel.SwitchRiskModel;
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntSwitchRisk.json") && switchRisk == null)
                throw new InvalidDataException("Invalid embedded switch risk model.");
            var approach=HuntLossModel.ApproachModel;
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntApproach.json") && approach==null)
                throw new InvalidDataException("Invalid approach model");
            var returns=HuntLossModel.ReturnModel;
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntReturn.json") && returns==null)
                throw new InvalidDataException("Invalid return model");
            var respawn=HuntLossModel.RespawnModel;
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntRespawn.json") && respawn==null)
                throw new InvalidDataException("Invalid respawn model");
            var place=HuntLossModel.PlaceModel;
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntPlace.json") && place==null)
                throw new InvalidDataException("Invalid place model");
            var leg=HuntLossModel.LegModel;
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntLeg.json") && leg==null)
                throw new InvalidDataException("Invalid leg model");
            var trail=HuntLossModel.TrailModel;
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntTrail.json") && trail==null)
                throw new InvalidDataException("Invalid trail model");
            var pack=HuntLossModel.PackModel;
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntPack.json") && pack==null)
                throw new InvalidDataException("Invalid pack model");
            var finish=HuntLossModel.FinishModel;
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntFinish.json") && finish==null)
                throw new InvalidDataException("Invalid finish model");
            var capacity=HuntLossModel.CapacityModel;
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntCapacity.json") && capacity==null)
                throw new InvalidDataException("Invalid capacity model");
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntShift.json") &&
                (shift==null || targets?.Model!=HuntLossModel.Adds))
                throw new InvalidDataException("A valid shift predictor requires the additional pursuit model.");
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntPull.json") &&
                (pull==null || targets?.Model!=HuntLossModel.Adds))
                throw new InvalidDataException("A valid pull predictor requires the additional pursuit model.");
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntPressure.json") && pressure == null)
                throw new InvalidDataException("Invalid embedded pressure model.");
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntTarget.json") && targets == null)
                throw new InvalidDataException("Invalid embedded target model.");
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntRetreat.json") && retreat == null)
                throw new InvalidDataException("Invalid embedded retreat model.");
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntExit.json") && exits == null)
                throw new InvalidDataException("Invalid embedded exit model.");
            if (typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntLoss.json") && shadow == null)
                throw new InvalidDataException("Invalid embedded hunt model.");
            var probe = new HuntTrainingFrame(3, Guid.NewGuid(), 1, 1, 1, 4, 14, 1, 0, 0, 0,
                "Fight", "Alive", true, false, false, false, 75, 100, null, null, 0, null, null,
                "Collect", 0, 1, 0, [new HuntUnit(1, 17, 14, 0, true, false, 28, 0, 0)
                    { VelocityX = -3, VelocityY = 0 }])
            {
                Exit = new(Guid.NewGuid(),true,2,1,[new(14,0,0,14,0,0,14)],"Arrived",null),
                Skills = [new(Guid.NewGuid(),0,1,2764,"openingThrow","confirmed",true,0,0,50,300,22,5,1,false,false,true)]
            };
            var replay = HuntTrainingFrame.Unpack(probe.Pack());
            if (replay.Run != probe.Run || replay.Hp != 75 || HuntLossModel.Exposure(replay) != "incoming" ||
                replay.Exit?.Id != probe.Exit.Id || replay.Exit.Options[0].Length != 14 ||
                replay.Skills is not [{ TargetLossPercent:5, Purpose:"openingThrow", Proactive:true }] ||
                !System.Text.Json.JsonSerializer.Serialize(replay).Contains("\"TargetLossPercent\":5",StringComparison.Ordinal) ||
                shadow != null && shadow.Predict(replay) != shadow.Predict(probe))
                throw new InvalidDataException("Hunt training round-trip failed.");
            if (shadow?.SurveyKeyVersion == 2)
            {
                var boundary = replay with { MaxHealth = 128 };
                var suffix = shadow.Model == HuntLossModel.EnvironmentModel ? "/incoming" : "";
                var expected = shadow.Buckets.GetValueOrDefault("4/combat/Fight/False/at-least-0/False/hp7" + suffix);
                if (shadow.Predict(boundary) != (expected?.Probability ?? shadow.Prior) ||
                    HuntLossModel.HealthBand(127) != 6 || HuntLossModel.HealthBand(128) != 7)
                    throw new InvalidDataException("Health band prediction failed.");
            }
            output.WriteLine(JsonSerializer.Serialize(new
            {
                shippedModels=ModelLibrary.ShippedVersion,
                shippedModelsHash=ModelLibrary.ShippedHash,
                huntSurveyKeyVersion = shadow?.SurveyKeyVersion,
                huntTraining = replay.Format, huntShadow = shadow?.Revision, huntExit = exits?.Revision, huntRetreat = retreat?.Revision,
                huntTarget = targets?.Revision,
                huntPressure = pressure?.Revision,
                huntPull = pull?.Revision,
                huntShift = shift?.Revision,
                huntCapacity = capacity?.Revision,
                huntFinish = finish?.Revision,
                huntRouteLoss = routeLoss?.Revision,
                huntClearance = clearance?.Revision,
                huntPatrol = patrol?.Revision,
                huntArea = area?.Revision,
                huntCycle = cycle?.Revision,
                huntApproach = approach?.Revision,
                huntSwitchRisk = switchRisk?.Revision,
                huntReturn = returns?.Revision,
                huntRespawn = respawn?.Revision,
                huntPlace = place?.Revision,
                huntLeg = leg?.Revision,
                huntTrail = trail?.Revision,
                huntPack = pack?.Revision,
                model = RogueLearningModel.ModelName,
                evolution = CombatEvolution.Version, onlineRoundTrip = restored.Samples,
                guidedRoundTrip = VerifyGuidedComparison(step),
                sequence = seed.Version, sequenceSamples = seed.Samples, sequencePatterns = seed.Patterns,
                sequenceSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sequences)),
                samples = model.Samples,
                sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(resource)),
                buildMs = prediction.BuildMs, finishMs = prediction.FinishMs, trusted = prediction.Trusted
            }));
            return 0;
        }
        catch (Exception error)
        {
            using var errors = new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false));
            errors.WriteLine(error.Message);
            return 1;
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
#if WOW_LOCAL_ENGINE
        if (args is ["--verify-ai-engine", var isolated]) return DebugEngine.Probe(isolated);
#endif
        if (args is ["--verify-combat-model"])
            return VerifyCombatModel();
        if (args is ["--verify-active-models"])
        {
            using var output=new StreamWriter(Console.OpenStandardOutput(),new System.Text.UTF8Encoding(false));
            try
            {
                var library=ModelLibrary.Default;
                var choice=library.State();
                var selected=library.Load(choice.Active);
                ModelLibrary.Activate(selected);
                var sequence=selected?.Seed??CombatSequenceModel.LoadSeed();
                output.WriteLine(JsonSerializer.Serialize(new {choice.Active,choice.Previous,choice.Highest,
                    Channel=selected?.Manifest.Channel??"embedded",Overrides=selected?.Manifest.Files,
                    CombatSamples=RogueLearningModel.Load().Samples,SequenceSamples=sequence.Samples,
                    SequenceHash=CombatSequenceModel.SeedSha256,Loss=HuntLossModel.Embedded?.Revision,
                    Exit=HuntLossModel.ExitModel?.Revision}));
                return 0;
            }
            catch(Exception e){output.WriteLine(e.Message);return 1;}
        }
#if DEBUG
        if(args is ["--model-center"] && ModelWorkshop.Available)
        {
            ApplicationConfiguration.Initialize();
            using var center=new ModelCenterForm();
            System.Windows.Forms.Application.Run(center);
            return 0;
        }
        if (args is ["--train-models"] or ["--preview-models"])
        {
            using var writer=new StreamWriter(Console.OpenStandardOutput(),new System.Text.UTF8Encoding(false)){AutoFlush=true};
            try { writer.WriteLine(ModelWorkshop.Train(activate:args[0]=="--train-models")); return 0; }
            catch(Exception e) {writer.WriteLine(e.Message);return 1;}
        }
#endif
        if (args is ["--probe-ft601", var endpoint])
        {
            try { return Ft601TransportProbe.OpenAndClose(DmaReadEndpoint.Parse(endpoint)); }
            catch (ArgumentException) { return Ft601TransportProbe.InvalidEndpoint; }
        }
        if (args is [WowRoutePositionProbe.Command or WowRoutePositionProbe.StreamCommand or WowMonsterProbe.Command or
            WowSkillProbe.Command or WowSkillProbe.PreviewCommand or WowHuntProbe.Command or WowSkillProbe.CleanupNpcCommand or
            WowSkillProbe.CampNpcCommand or WowSkillProbe.BagInventoryCommand or WowSkillProbe.QuiverArrowsCommand or WowSkillProbe.CharacterCommand,
            var probeEndpoint])
        {
            Console.SetIn(new StreamReader(Console.OpenStandardInput(), System.Text.Encoding.UTF8));
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
            Console.SetError(new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
            return args[0] switch
            {
                WowMonsterProbe.Command => WowMonsterProbe.Run(probeEndpoint),
                WowSkillProbe.Command or WowSkillProbe.PreviewCommand or WowSkillProbe.CleanupNpcCommand or
                    WowSkillProbe.CampNpcCommand or WowSkillProbe.BagInventoryCommand or WowSkillProbe.QuiverArrowsCommand or WowSkillProbe.CharacterCommand =>
                    WowSkillProbe.Run(probeEndpoint, args[0]),
                WowHuntProbe.Command => WowHuntProbe.Run(probeEndpoint),
                _ => WowRoutePositionProbe.Run(probeEndpoint, stream: args[0] == WowRoutePositionProbe.StreamCommand)
            };
        }

        var root = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var paths = WowDataPaths.Current;
        var desktop = args.Length == 0 || args is ["--hardware"];
        ConsoleWorkspace? workspace = null;
        try
        {
            if (args is ["--bundle-navigation-data", var clientDirectory, var destination])
            {
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
                Console.SetError(new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
                using var archive = new CascArchive(WowClientDirectory.RequireMatching(clientDirectory));
                using var cancellation = new CancellationTokenSource();
                Console.CancelKeyPress += (_, eventArgs) =>
                {
                    eventArgs.Cancel = true;
                    cancellation.Cancel();
                };
                var result = NavigationDataExporter.Export(archive, destination, Console.WriteLine, cancellation.Token);
                var report = Path.Combine(destination, "navigation-maps.json");
                File.WriteAllText(report, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
                Console.WriteLine($"已导出 {result.Maps.Count(map => map.Included)}/{result.Maps.Count} 张地图，共 {result.Resources} 项寻路资源。");
                return 0;
            }
            if (args is ["--verify-navigation-cache", _, _] or ["--verify-navigation-cache", _, _, _])
            {
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
                Console.SetError(new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
                NavigationMeshCache.Verify(args[1], args[2], args.Length == 4
                    ? uint.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture) : null, Console.WriteLine, default);
                return 0;
            }
            if (args is ["--prepare-navigation", _] or ["--prepare-navigation", _, _] or
                ["--prebuild-navigation-mesh", _, _] or ["--prebuild-navigation-mesh", _, _, _]
                or ["--prebuild-navigation-mesh", _, _, _, "--include-detailed" or "--complete"])
            {
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
                Console.SetError(new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
                using var cancellation = new CancellationTokenSource();
                Console.CancelKeyPress += (_, eventArgs) =>
                {
                    eventArgs.Cancel = true;
                    cancellation.Cancel();
                };
                var shared = args[0] == "--prepare-navigation";
                var complete = shared || args.Length > 3 && args[^1] == "--complete";
                var detailed = complete || args.Length > 3 && args[^1] == "--include-detailed";
                var mapArg = shared ? 2 : 3;
                var mapId = args.Length > mapArg && !args[mapArg].StartsWith("--", StringComparison.Ordinal)
                    ? uint.Parse(args[mapArg], System.Globalization.CultureInfo.InvariantCulture) : (uint?)null;
                var outputDirectory = shared ? NavigationMeshCache.SharedPreparedRoot(args[1]) : args[2];
                var parallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
                if (shared)
                {
                    NavigationMeshCache.PrepareShared(args[1], outputDirectory, mapId, Console.WriteLine, cancellation.Token, parallelism);
                    return 0;
                }
                using var cache = new NavigationMeshCache(outputDirectory, memoryTileLimit: 0, requireStorage: true);
                ClientGroundNavigation.Prebuild(args[1], cache, mapId,
                    (map, completed, total) => Console.WriteLine($"{map}: {completed}/{total}"), cancellation.Token, detailed, parallelism, complete);
                if (complete) NavigationMeshCache.Verify(args[1], outputDirectory, mapId, Console.WriteLine, cancellation.Token);
                Console.WriteLine($"built={cache.Statistics.Builds} disk={cache.Statistics.DiskHits} " +
                    $"decodes={cache.Statistics.Decodes} sharedWaits={cache.Statistics.SharedWaits}");
                return 0;
            }
            if (args is ["--decode-log", var input, var output])
            {
                FileLogCodec.DecodeFile(input, output);
                return 0;
            }
            if (args is ["--pick-key"] or ["--pick-key", _])
            {
                try
                {
                    var pickerPaths = new WowServiceEnvironment().ResolvePaths(root, ProductConfiguration.Load(root));
                    UiText.Language = new JsonManagerSettingsStore(pickerPaths.Settings).ReadPublished().UiLanguage;
                }
                catch (Exception error) when (error is JsonException || AccountEditDialogs.IsSetupError(error))
                {
                    UiText.Language = UiText.Chinese;
                }
                ApplicationConfiguration.Initialize();
                using var picker = new KeyboardPickerDialog(args.Length == 2 ? args[1] : null);
                if (picker.ShowDialog() != DialogResult.OK) return 2;
                Console.WriteLine(picker.SelectedKey);
                return 0;
            }
            var product = ProductConfiguration.Load(root);
            if (args is ["--update-probe", var job])
            {
                var probePaths = new WowDataPaths(UpdateClient.VerifyProbeJob(root, job));
                WorkflowProbe.Verify();
                ApplicationConfiguration.Initialize();
                workspace = new ConsoleWorkspace(root, probePaths, product);
                using var probe = CreateForm(workspace, hardwareOnly: false);
                _ = probe.Handle;
                return 0;
            }
            var serviceEnvironment = new WowServiceEnvironment();
            paths = serviceEnvironment.ResolvePaths(root, product);

            if (args is ["--worker", var launch, var expectedPipe])
                return RunWorker(launch, paths, product, expectedPipe, serviceEnvironment);
            if (args is ["--device-id"])
            {
                var identity = new WindowsDeviceIdentityProvider(product.PackageId).GetDeviceHash();
                if (!identity.Success) throw new InvalidOperationException(identity.Error);
                Console.WriteLine(identity.Value);
                return 0;
            }
            if (args is ["--list-processes", var name])
            {
                Console.WriteLine(JsonSerializer.Serialize(new WindowsProcessResolver(new WindowsProcessResolverOptions())
                    .ListTargets(name)));
                return 0;
            }
            if (args is ["--discover-devices"])
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                Console.WriteLine(JsonSerializer.Serialize(new WindowsHardwareDevices()
                    .DiscoverAsync(timeout.Token).GetAwaiter().GetResult()));
                return 0;
            }

            var commandWorker = args is ["--worker-start" or "--worker-status" or "--worker-stop", _];
            if (!desktop && !commandWorker) return 2;
            if (!UpdateClient.ManagerCanStart(root))
                throw new InvalidOperationException(UiText.Format("有更新正在安装或等待恢复，请运行 {0}。", product.InstallerExecutable));

            using var manager = new Mutex(false, @"Local\WOWwow.Manager." + WorkerProcessFiles.Identity(paths.Root), out var first);
            if (!first) throw new InvalidOperationException(UiText.Get("这个数据目录已有主界面或管理命令正在运行。"));
            if (!UpdateClient.ManagerCanStart(root))
                throw new InvalidOperationException(UiText.Get("更新已开始，客户端稍后自动打开。"));
            if (commandWorker && args[0] == "--worker-start" && product.RequireAuthorization)
                throw new InvalidOperationException(UiText.Get("启用授权的后台任务请从主界面启动，主界面负责续期。"));

            workspace = new ConsoleWorkspace(root, paths, product, serviceEnvironment: serviceEnvironment);
            if (commandWorker)
            {
                ChildProcess.KeepStandardHandlesLocal();
                if (!Guid.TryParse(args[1], out var id) || id == Guid.Empty) return 2;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                var runtime = workspace.Runtime;
                if (args[0] == "--worker-start") runtime.StartAsync(id, timeout.Token).GetAwaiter().GetResult();
                if (args[0] == "--worker-stop") runtime.StopAsync(id, timeout.Token).GetAwaiter().GetResult();
                runtime.RefreshAsync(id, timeout.Token).GetAwaiter().GetResult();
                Console.WriteLine(JsonSerializer.Serialize(runtime.Get(id)));
                return 0;
            }

            ApplicationConfiguration.Initialize();
            System.Windows.Forms.Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            if (product.RequireAuthorization)
            {
                UiText.Language = workspace.CurrentSettings.UiLanguage;
                var state = workspace.License.InitializeAsync().GetAwaiter().GetResult();
                if (!state.IsAuthorized)
                {
                    using var activation = new LicenseActivationForm(workspace.License, state, product.ProductName)
                    {
                        StartPosition = FormStartPosition.CenterScreen,
                        ShowInTaskbar = true
                    };
                    if (activation.ShowDialog() != DialogResult.OK || !workspace.License.IsAuthorized) return 1;
                }
            }
            if (args is not ["--hardware"])
            {
                try { new RadarNpcDatabase(workspace.Paths.CampNpcs, workspace.Logger).ImportBuiltIn(); }
                catch (Exception error) { workspace.Logger.Error("radar.npc.builtin_import_failed", error); }
            }
#if WOW_LOCAL_ENGINE
            using var engine = args is ["--hardware"] ? null : new DebugEngine(paths.Root);
#endif
            using var form = CreateForm(workspace, hardwareOnly: args is ["--hardware"]);
            using var modelUpdates = new ModelUpdates(workspace.Logger);
            if(args.Length==0) modelUpdates.Start();
            System.Windows.Forms.Application.Run(form);
            return 0;
        }
        catch (Exception error)
        {
            if (workspace is not null) workspace.Logger.Error("manager.unhandled_failure", error);
            else if (desktop) WriteStartupError(paths, error);
            if (desktop) ThemedMessage.Show(null, UiText.Get(error.Message), UiText.Get("启动错误"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            else Console.Error.WriteLine(UiText.Get(error.Message));
            return 1;
        }
        finally
        {
            if (workspace is not null)
            {
                try { workspace.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult(); }
                catch (Exception error) { WriteStartupError(paths, error); }
            }
        }
    }

    private static Form CreateForm(ConsoleWorkspace workspace, bool hardwareOnly)
    {
        UiText.Language = workspace.CurrentSettings.UiLanguage;
        var guard = CreateDeviceGuard(workspace.Paths, workspace.Product);
        var hardware = new JsonHardwareProfileStore(workspace.Paths.Hardware);
        var accounts = new JsonAccountProfileStore(workspace.Paths.Accounts);
        var setup = new HardwareSetup(hardware,
            new WindowsHardwareDevices(Path.Combine(workspace.InstallRoot, workspace.Product.ClientExecutable), guard),
            () => AccountSetup.ReadDmaOccupancy(accounts, hardware, workspace.Runtime));
        var executable = Path.Combine(workspace.InstallRoot, workspace.Product.ClientExecutable);
        var snapshots = new DmaGameSnapshotReader(setup, guard, executable, workspace.Workers);
        var routeExecutor = new DmaRouteExecutor(snapshots, guard, executable, workspace.Logger);
        var radarMaps = new JsonNavigationRadarStore(workspace.Paths.RadarMaps, WowNavigationMaps.DataBuild.Revision);
        var merchantSale = new DmaMerchantSale(snapshots, guard, executable, workspace.Logger,
            workspace.NavigationClient.Resolve, radarMaps, workspace.NavigationCache, workspace.Paths.CampNpcs);
        var coordinateNavigator = new DmaCoordinateNavigator(snapshots, routeExecutor, workspace.Logger, radarMaps, workspace.NavigationCache, workspace.Paths.CampNpcs);
        var accountSetup = new AccountSetup(accounts, setup, new WindowsLoginPasswordProtector());
        if (hardwareOnly) return new HardwareForm(setup, accountSetup) { Text = workspace.Product.ProductName + UiText.Get(" · 硬件配置") };
        var manager = new AccountManagerForm(accountSetup, setup, workspace,
                (account, token) => Task.Run(() => snapshots.ReadPositionAsync(account, token), token),
                (account, request, progress, token) => Task.Run(() => routeExecutor.ExecuteAsync(account, request, progress, token), token),
                (account, token) => Task.Run(() => snapshots.ReadMonstersAsync(account, token), token),
                (account, token) => Task.Run(() => snapshots.ReadSkillsAsync(account, token), token),
                readCleanupNpc: (account, token) => Task.Run(() => snapshots.ReadCleanupNpcAsync(account, token), token),
                readInventory: (account, token) => Task.Run(() => snapshots.ReadBagInventoryAsync(account, token), token),
#if WOW_LOCAL_AUCTION
                listScanBags: (account, rule, progress, token) =>
                    Task.Run(() => merchantSale.ListScanBagsAsync(account, rule, progress, token), token),
                collectScanMail: (account, mailbox, progress, token) =>
                    Task.Run(() => merchantSale.CollectMailAsync(account, mailbox, progress, token), token),
                readScanMailbox: (account, token) => Task.Run(() => merchantSale.BindMailboxAsync(account, token), token),
                refreshMaterials: (account, rule, progress, token) =>
                    Task.Run(() => merchantSale.MaterialsAsync(account, rule, progress, token), token),
                scanAuction: (account, rule, progress, token) =>
                    Task.Run(() => merchantSale.ScanAsync(account, rule, progress, token), token),
#endif
                sellInventory: (account, settings, token) => Task.Run(() => merchantSale.ExecuteAsync(account, settings, token), token),
                navigate: (account, request, progress, token) =>
                    Task.Run(() => coordinateNavigator.NavigateAsync(account, request, progress, token), token),
                readNavigationPosition: (account, token) => Task.Run(() => coordinateNavigator.ReadCurrentAsync(account, token), token),
                radarMaps: radarMaps,
                inspectRadar: (directory, center, floor, destination, doors, viewport, token) =>
                    Task.Run(() => ClientGroundNavigation.Inspect(directory, center, floor, destination, doors, token,
                        workspace.NavigationCache, viewport), token),
                validateRadarDoor: (directory, mapId, door, token) =>
                    Task.Run(() => ClientGroundNavigation.ValidateDoor(directory, mapId, door, token, workspace.NavigationCache), token),
                readCharacter: snapshots.ReadCharacterAsync, watchRadarPosition: snapshots.WatchRadarPositionAsync,
                testMouse: (account, trial, token) => Task.Run(() => snapshots.TestMouseAsync(account, trial, token), token),
                scanCampNpcs: (account, token) => Task.Run(async () =>
                {
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    var survey = await snapshots.ReadCampNpcsAsync(account, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    workspace.Logger.Info("radar.npc.manual", new Dictionary<string, object?> {
                        ["map"] = survey.Session.Map, ["elapsedMs"] = timer.ElapsedMilliseconds, ["count"] = survey.Npcs.Length });
                    return RadarNpcCollector.Save(workspace.Paths.CampNpcs, survey.Npcs, workspace.Logger, "manual");
                }, token));
        manager.Shown += (_, _) => workspace.WarmNavigation();
        return manager;
    }

    private static int RunWorker(string launch, WowDataPaths paths, ProductConfiguration product, string expectedPipe,
        WowServiceEnvironment environment)
    {
        var file = Path.GetFullPath(launch);
        var folder = Path.GetDirectoryName(file)!;
        if (!string.Equals(Path.GetDirectoryName(folder), paths.Workers, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(Path.GetFileName(folder), "N", out var workerId) || Path.GetFileName(file) != "launch.json")
            throw new InvalidDataException(UiText.Get("后台启动配置不在当前数据目录。"));
        var settings = new WorkerLogSettings(paths, environment.FileLoggingOverride);
        using var logger = new FileAppLogger(paths.WorkerLogs(workerId), globalSettings: settings.Read);
        try
        {
            var accounts = new JsonAccountProfileStore(paths.Accounts);
            var hardware = new JsonHardwareProfileStore(paths.Hardware);
            using var cloud = new CloudPlanClient(paths, environment);
            var routes = new JsonSharedRouteStore(paths.SharedRoutes);
            var filters = new JsonSharedMonsterFilters(paths.SharedMonsterFilters);
            var maintenanceSchemes = new JsonMaintenanceSchemeStore(paths.MaintenanceSchemes);
            var radarBuild = WowNavigationMaps.DataBuild.Revision;
            var localRadar = new JsonNavigationRadarStore(paths.RadarMaps, radarBuild);
            var snapshotAccess = new WorkerSnapshotAccess();
            var activity = new WorkerActivityTracker(TimeProvider.System);
            long killCount = 0;
            var recoveryRequested = 0;
            var worldRestarts = 0;
            var requestedWorldRestart = 0;
            using var workerStop = new CancellationTokenSource();
            Core.Hunting.HuntDeathCounter deaths = null!;
            var workflows = new WorkerWorkflowStore(folder);

            void Begin(bool recovery, bool scheduled)
            {
                workflows.Begin(recovery, scheduled);
                deaths = WorkerDeathGuard.Create(folder, workerId, logger, workerStop.Cancel);
            }

            return WorkerProcessHost.RunAsync(file, async (id, token) =>
            {
                if (deaths.Stopped || WorkerWorkflowStore.BagReturnStopped(folder))
                {
                    workerStop.Cancel();
                    return;
                }
                if (!Authorized())
                    throw new InvalidOperationException(UiText.Get("主界面的授权会话已结束。"));
#if WOW_LOCAL_ENGINE
                using var engine = new DebugEngine(paths.Root);
#endif
                var initialStamp = WorkerLiveSettings.Stamp(paths);
                var account = accounts.Load().SingleOrDefault(profile => profile.Id == id);
                var plans = new WeeklyRestPlanStore(paths.Workers, TimeProvider.System);
                if (account != null)
                    await plans
                        .EnsureAsync([account], logger, token, workerStarted: true).ConfigureAwait(false);
                var configuration = account is null ? null :
                    await AccountRunConfiguration.ResolveAsync(account, cloud, routes, filters, logger, token, maintenanceSchemes);
                var automation = configuration?.Automation;
                if (configuration is not null && automation is not null && account is not null &&
                    (account.HardwareProfileId.HasValue || automation.AutoHuntEnabled || automation.HasSkillWork ||
                     !string.IsNullOrWhiteSpace(account.CharacterName)))
                {
                    var binding = hardware.Load().SingleOrDefault(profile => profile.Id == account.HardwareProfileId)
                        ?? throw new InvalidOperationException(UiText.Get("请先为这个账号绑定 DMA 和 KMBox。"));
                    Core.Radar.INavigationRadarStore radar = configuration.RadarMaps is { } maps
                        ? new CloudNavigationRadarStore(radarBuild, maps) : localRadar;
                    var readCache = new WorkerReadCacheSettings(new(paths.Settings), logger);
                    var rhythm = new WorkerRhythmSettings(paths.Accounts, accounts, account, logger, plans);
                    var live = new WorkerLiveSettings(account, configuration, initialStamp, () => WorkerLiveSettings.Stamp(paths),
                        async ct =>
                        {
                            var updated = accounts.ReadPublished().Single(profile => profile.Id == id);
                            var run = await AccountRunConfiguration.ResolveAsync(updated, cloud, routes, filters, logger, ct, maintenanceSchemes);
                            if (run.Automation.AutoHuntEnabled && !automation.AutoHuntEnabled)
                                ValidateFreeNavigation(new NavigationClientSettings(paths));
                            return (updated, run);
                        }, logger, token, activity.Settings);
                    activity.Settings(initialStamp, false, false);
                    var cache = NavigationMeshCache.ForRuntime(paths, AppContext.BaseDirectory,
                        usePreparedMap: new JsonManagerSettingsStore(paths.Settings).ReadPublished().UsePreparedNavigationMap);
                    var clientSettings = new NavigationClientSettings(paths);
                    ClientGroundNavigation.WarmHuntStart(clientSettings.Resolve, automation, cache, logger, token);
                    var worker = new DmaSkillWorker(CreateDeviceGuard(paths, product), AppContext.BaseDirectory, logger, radar, CreateHuntNavigation,
                        readCache.Read, paths.CampNpcs, workflows, worldRestarts,
                        attempt => Volatile.Write(ref requestedWorldRestart, attempt), readRhythm: rhythm.Read, scheduledAction: rhythm.ScheduledAction,
                        restUntil: rhythm.RestUntil, learningAccount: id,
                        stopAfterBagReturn: () =>
                        {
                            try { workflows.MarkBagReturnStopped(); }
                            finally { workerStop.Cancel(); }
                        },
                        reportActivity: activity.Report, reportBehavior: activity.ReportBehavior, live: live, updateNavigation: run =>
                        {
                            automation = run.Automation;
                            radar = run.RadarMaps is { } updatedMaps ? new CloudNavigationRadarStore(radarBuild, updatedMaps) : localRadar;
                            return radar;
                        });
                    await worker.RunAsync(automation, binding, Authorized, configuration.ExcludedMonsters,
                        configuration.RevivePriorities, token, snapshotAccess, () => Interlocked.Increment(ref killCount), deaths,
                        account.CharacterName, account.PointMouseMovement, () => Interlocked.Exchange(ref recoveryRequested, 1));
                    activity.Report("待命中");
                    if (!automation.HasSkillWork) await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return;

                    DmaHuntNavigation CreateHuntNavigation()
                    {
                        if (automation.AutoHuntEnabled) ValidateFreeNavigation(clientSettings);
                        return new(clientSettings.Resolve, radar, automation.Obstacle, cache, logger, npcFile: paths.CampNpcs)
                            { SmoothNavigation = automation.SmoothNavigation };
                    }

                    static void ValidateFreeNavigation(NavigationClientSettings clientSettings)
                    {
                        var directory = clientSettings.Resolve();
                        if (directory.Length == 0)
                            throw new InvalidOperationException(UiText.Get("请在全局设置中选择魔兽世界客户端目录。"));
                        if (!BundledNavigationArchive.Exists(directory)) WowClientDirectory.RequireMatching(directory);
                    }
                }
                await Task.Delay(100, token);
            }, logger,
                TimeSpan.FromSeconds(2), token: workerStop.Token, expectedProduct: product.PackageId, expectedPipe: expectedPipe,
                readSnapshot: (method, cancellation) => Authorized() ? snapshotAccess.ReadAsync(method, cancellation) :
                    throw new InvalidOperationException(UiText.Get("主界面的授权会话已结束。")),
                readActivity: () => activity.Current,
                readKillCount: () => Interlocked.Read(ref killCount), readDeathCount: () => deaths.Count,
                recoveryRequested: () => Volatile.Read(ref recoveryRequested) != 0, onLaunch: Begin,
                onWorldRestarts: count => worldRestarts = count,
                requestedWorldRestart: () => Volatile.Read(ref requestedWorldRestart)).GetAwaiter().GetResult();

            bool Authorized() => !product.RequireAuthorization || WorkerAuthorization.CanRun(paths.Root);
        }
        catch (Exception error)
        {
            logger.Error("worker.unhandled_failure", error);
            throw;
        }
    }

    internal static DeviceProbeGuard CreateDeviceGuard(WowDataPaths paths, ProductConfiguration product) =>
        product.HonorRoadhogHardwareLocks ? new DeviceProbeGuard()
            : new DeviceProbeGuard(Path.Combine(paths.Root, "device-leases.json"), sharedRoadhogLocks: false);

    private static void WriteStartupError(WowDataPaths paths, Exception error)
    {
        try
        {
            using var log = new FileAppLogger(paths.Logs);
            log.Error("manager.startup_failed", error);
        }
        catch { }
    }
}
