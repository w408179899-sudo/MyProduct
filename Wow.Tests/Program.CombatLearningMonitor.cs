using System.Text.Json;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Localization;
using Wow.Desktop.Accounts;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Paths;
using Wow.Updater;

namespace Wow.Tests;

internal static partial class Program
{
    private static void CombatLearningMonitor()
    {
        var language = UiText.Language;
        var previousContext = SynchronizationContext.Current;
        var ui = FormContext.Value;
        try
        {
            foreach (var locale in new[] { UiText.Chinese, UiText.English })
            {
                UiText.Language = locale;
                using var fixture = new Fixture();
                var accounts = fixture.NewAccounts();
                var id = accounts.Add(Profile(1), "RoleA", fixture.Online);
                var other = accounts.Add(Profile(2), "RoleB", fixture.Online);
                var runtime = new FakeAccountRuntime();
                var paths = new WowDataPaths(fixture.Root);
                var workspace = new ConsoleWorkspace(fixture.Root, paths, new ProductConfiguration(), runtime);
                using var workspaceCleanup = new TestWorkspaceCleanup(workspace);
                var directory = Path.GetDirectoryName(paths.CampNpcs)!;
                var writer = new CombatLearningStore(directory, workspace.Logger);
                var key = CombatLearningStore.Profile(id, Guid.NewGuid(), 4, CombatProgress.BaselineVersion)!;
                var progress = new CombatProgress { Battles = 2, Kills = 2, Proposed = 4, Trained = 3,
                    Changed = 2, Confirmed = 1, ControlMs = 11000, ControlCount = 1,
                    Sequences = new CombatSequenceModel() };
                progress.Sequences.Learn("a",
                    [new CombatStep(0, 1, 100, 287, 58, 2, 1757, 6760, 1757, 0, 1757, "test", "confirmed")
                        { Acknowledged = true }], 1000);
                writer.Enqueue(new CombatRecord(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-1), 4, 13, 18, 13, 200, 7900,
                    "kill", false, [])
                {
                    ProfileKey = key, ProfileRevision = 1, ProfileVersion = CombatProgress.BaselineVersion,
                    EvolutionState = new CombatProgress().Save(new CombatEvolution(7)),
                    Timeline = JsonSerializer.SerializeToUtf8Bytes(new { CycleMs = 9000 })
                });
                writer.Enqueue(new CombatRecord(Guid.NewGuid(), DateTimeOffset.UtcNow, 4, 13, 18, 13, 200, 4600,
                    "kill", false, [])
                {
                    ProfileKey = key, ProfileRevision = 2, ProfileVersion = CombatProgress.BaselineVersion,
                    EvolutionState = progress.Save(new CombatEvolution(11)),
                    Timeline = JsonSerializer.SerializeToUtf8Bytes(new BattleTimeline
                    {
                        ThrowOpening = new(25,20,5,500,true,false),
                        CycleMs = 5678, Clean = true, Complete = true, Equipment="PRIVATE_MARKER", Loadout="PRIVATE_MARKER",
                        Sequences =
                        [
                            new() { Prefix = [], Baseline = 1757, Suggested = 6760, Selected = 6760, Actual = 0,
                                Reason = "unsafe", Result = "blocked", AtMs = 100, Estimates = [] },
                            new() { Prefix = [2764], Baseline = 1757, Suggested = 6760, Selected = 1757, Actual = 1757,
                                Reason = "shadow", Result = "confirmed", AtMs = 300, StateChanged = true,
                                Estimates = [new() { SpellId = 6760, Samples = 8, ExpectedMs = 880, Continuation = [14251] }] },
                            new() { Prefix = [2764, 1757], Baseline = 1757, Suggested = 6760, Selected = 6760, Actual = 6760,
                                Reason = "trial", Result = "confirmed", AtMs = 1300, ObservedMs = 730,
                                ActionIndex = 1, Discovery = new(7,6,3,true),
                                Estimates = [new() { SpellId = 6760, Samples = 9, LocalSamples = 5, ExpectedMs = 720, Continuation = [14251] }] }
                        ],
                        Actions = [new StageDecision(new EvolutionChoice("pursuit", "observed", "chase",
                            ["chase", "throw"], "throw", "throw", "trial", 0.2, true, 2, 785, 870, 12, 6, Guid.NewGuid()),
                            3900, 0, 40, 1, 22, 10) { Result = "confirmed", ObservedMs = locale == UiText.Chinese ? 700 : null },
                            new StageDecision(new EvolutionChoice("sequence", "sequence", "1757",
                                ["1757","6760"],"6760","6760","trial",.5,true,1,null,null,1,0,Guid.NewGuid())
                                {Guided=true,SharedCredits=9},1300,300,90,3,46,2)
                                {Result="confirmed", Comparison=new(3,2,true,false,false)}]
                    })
                });
                writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
                var trainingPath = Path.Combine(directory,"example.jsonl.gz");
                var trainingReader = new CombatLearningStore(directory,workspace.Logger);
                try
                {
                    Require(trainingReader.ExportTraining(key,trainingPath)==2);
                    Require(trainingReader.ExportTraining(new string('F',64),trainingPath)==0);
                    using var data = new System.IO.Compression.GZipStream(File.OpenRead(trainingPath),
                        System.IO.Compression.CompressionMode.Decompress);
                    using var text = new StreamReader(data);
                    var content = text.ReadToEnd();
                    Require(!content.Contains(key) && !content.Contains("PRIVATE_MARKER") &&
                        !content.Contains("Scope") && !content.Contains("Context"));
                    var records = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    Require(records.Length==3 && records[1].Contains("combat-training-v2") &&
                        records[2].Contains("combat-training-end-v2"));
                    using var exported = JsonDocument.Parse(records[1]);
                    var timeline=exported.RootElement.GetProperty("Timeline");
                    Require(timeline.GetProperty("ThrowOpening").GetProperty("InitialRange").GetDouble()==25 &&
                        timeline.GetProperty("Actions")[1].GetProperty("Selected").GetString()=="6760");
                }
                finally { trainingReader.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                runtime.StartAsync(id, default).GetAwaiter().GetResult();
                using var manager = new AccountManagerForm(accounts, fixture.Setup, workspace)
                    { ShowInTaskbar = false, Opacity = 0 };
                manager.Show();
                var grid = Find<DataGridView>(manager, "accountList");
                var monitor = Find<Button>(manager, "openCombatLearning");
                PumpUntil(() => grid.Rows.Count == 2 && monitor.Enabled);
                Require(monitor.Text == (locale == UiText.English ? "Combat AI" : "战斗学习"));
                grid.ClearSelection();
                Require(!monitor.Enabled);
                grid.Rows.Cast<DataGridViewRow>().Single(r => ((AccountProfile)r.Tag!).Id == other)
                    .Cells["checked"].Value = true;
                grid.CurrentCell = grid.Rows.Cast<DataGridViewRow>().Single(r => ((AccountProfile)r.Tag!).Id == id)
                    .Cells["account"];
                grid.Rows[grid.CurrentRow!.Index].Selected = true;
                // Shown starts an asynchronous load, just like clicking Refresh later.
                SynchronizationContext.SetSynchronizationContext(ui);
                monitor.PerformClick();
                PumpUntil(() => manager.OwnedForms.Any(f => f.Name == "combatLearning"));
                var form = manager.OwnedForms.Single(f => f.Name == "combatLearning");
                form.Opacity = 0;
                var freeze = Find<Button>(form, "combatFreeze");
                var reset = Find<Button>(form, "combatReset");
                var export = Find<Button>(form, "combatExport");
                var refresh = Find<Button>(form, "combatRefresh");
                PumpUntil(() => export.Enabled && Find<ComboBox>(form, "combatProfiles").Items.Count == 1);
                var training=Find<Button>(form,"combatTrainingExport");
                var hunt=Find<Button>(form,"huntTrainingExport");
                Require(hunt.Enabled && hunt.Visible && hunt.Right<=hunt.Parent!.ClientSize.Width);
                Require(training.Enabled && training.Visible && training.Right<=training.Parent!.ClientSize.Width);
                var battles = Find<ComboBox>(form, "combatRecent");
                Require(battles.Items.Count == 2 && battles.Text.Contains("4600"));
                var detail = Find<Label>(form, "combatLatest").Text;
                Require(detail.Contains("785 ms") && detail.Contains("700 ms") == (locale == UiText.Chinese));
                var steps = Find<ComboBox>(form, "combatSequenceSteps");
                var trace = Find<Label>(form, "combatSequence");
                var summary = Find<Label>(form, "combatSequenceSummary");
                Require(summary.Text.Contains(locale == UiText.English ? "Actions 1" : "1 次动作"));
                Require(summary.Text.Contains(locale == UiText.English ? "Patterns 1" : "1 种组合"));
                Require(steps.Items.Count == 3 && steps.SelectedIndex == 0 && trace.Text.Contains("720 ms"));
                Require(steps.Items[0]!.ToString()!.Contains(locale==UiText.English ? "Early trial" : "少攒一星"));
                Require(steps.Items[0]!.ToString()!.Contains(locale==UiText.English ? "Trials 3 Controls 2" : "试用 3 对照 2"));
                Require(trace.Text.Contains("730 ms") && trace.Text.Contains(locale == UiText.English ? "5 local" : "本角色 5"));
                Require(trace.Text.Contains(locale == UiText.English ? "Eviscerate" : "刺骨"));
                Require(trace.Text.Contains("2764") && trace.Text.Contains("14251") && trace.Text.Contains("6760") &&
                    trace.Text.Contains(locale == UiText.English ? "Intervened" : "已干预"));
                steps.SelectedIndex = 1;
                Require(trace.Text.Contains("880 ms") && trace.Text.Contains("1757") &&
                    trace.Text.Contains(locale == UiText.English ? "State changed" : "状态已变") &&
                    trace.Text.Contains(locale == UiText.English ? "Suggestion only" : "仅建议"));
                steps.SelectedIndex = 2;
                Require(trace.Text.Contains(locale == UiText.English ? "Not submitted" : "未提交") &&
                    trace.Text.Contains(locale == UiText.English ? "blocked" : "已拦截") &&
                    !trace.Text.Contains(locale == UiText.English ? "Intervened" : "已干预"));
                battles.SelectedIndex = 1;
                Require(!steps.Enabled && steps.Items.Count == 0 && !trace.Text.Contains("6760"));
                battles.SelectedIndex = 0;
                Require(steps.Enabled && steps.Items.Count == 3 && trace.Text.Contains("720 ms"));
                form.Size = form.MinimumSize;
                form.PerformLayout();
                foreach (var line in trace.Text.Split(Environment.NewLine))
                    Require(TextRenderer.MeasureText(line, trace.Font).Width <= trace.Width - trace.Padding.Horizontal);
                Require(!freeze.Enabled && !reset.Enabled && runtime.Get(id).Active);
                Require(Find<Label>(form, "combatTrained").Text == "3" &&
                    Find<Label>(form, "combatProposed").Text == "4" &&
                    Find<Label>(form, "combatChanged").Text == "2" &&
                    Find<Label>(form, "combatConfirmed").Text == "1");
                monitor.PerformClick();
                Require(manager.OwnedForms.Count(f => f.Name == "combatLearning") == 1);
                runtime.StopAsync(id, default).GetAwaiter().GetResult();
                // Mimic the WinForms message loop for asynchronous button handlers.
                SynchronizationContext.SetSynchronizationContext(ui);
                refresh.PerformClick();
                PumpUntil(() => freeze.Enabled && reset.Enabled);
                SynchronizationContext.SetSynchronizationContext(ui);
                freeze.PerformClick();
                PumpUntil(() => freeze.Enabled && freeze.Text == (locale == UiText.English ? "Resume" : "恢复学习"));
                var reader = new CombatLearningStore(directory, workspace.Logger);
                Require(reader.Frozen(key) && reader.Profiles(other).Count == 0);
                reader.DisposeAsync().AsTask().GetAwaiter().GetResult();
                foreach (var control in new Control[] { refresh, freeze, reset, export, steps, trace, summary })
                {
                    var bounds = form.RectangleToClient(control.RectangleToScreen(control.ClientRectangle));
                    Require(control.Visible && form.ClientRectangle.Contains(bounds));
                }
                form.Close();
                PumpUntil(() => form.IsDisposed);
            }
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            UiText.Language = language;
        }
    }
}
