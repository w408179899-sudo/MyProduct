using Wow.Application.Input;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed record TrainerUi(SkillGameSession Session, CursorSnapshot Cursor, Rectangle Gossip,
    string? Title, string? Lesson, Rectangle Row, Rectangle Train, int Cost, bool Blocked)
{
    internal Rectangle Accept { get; init; }
    internal static bool ConfirmSkinning(string kind, string text, string label) =>
        kind == "CONFIRM_PROFESSION" && label is "接受" or "Accept" &&
        (text.Contains("|cffffd200剥皮|r", StringComparison.Ordinal) ||
         text.Contains("|cffffd200Skinning|r", StringComparison.Ordinal));

    internal bool Open => Title != null || !Gossip.IsEmpty;
    internal bool Apprentice => Lesson is "初级剥皮" or "初級剝皮" or "Apprentice Skinning";
}

internal sealed record KnifeStock(bool Present);
internal sealed record SkinningBook(bool Learned);
internal interface ITrainerSource
{
    SkillObservation<KnifeStock> ObserveKnife(SkillGameSession session, CancellationToken token);
    SkillObservation<SkinningBook> ObserveSkinning(CancellationToken token);
    SkillObservation<TrainerUi> ObserveTrainer(SkillGameSession session, CancellationToken token);
}

internal sealed partial class WowSkillReader : ITrainerSource
{
    public SkillObservation<KnifeStock> ObserveKnife(SkillGameSession session, CancellationToken token)
        => new(new(_units.CarriesEntry(session, 7005, token)), true);

    public SkillObservation<SkinningBook> ObserveSkinning(CancellationToken token) =>
        new(new(_book.HasSkinning(token)), true);

    public SkillObservation<TrainerUi> ObserveTrainer(SkillGameSession session, CancellationToken token) =>
        new((_recoveryUi ??= new(_memory)).ReadTrainer(session, token), true);
}

internal sealed partial class WowRecoveryUi
{
    internal TrainerUi ReadTrainer(SkillGameSession session, CancellationToken token)
    {
        var (_, globals, viewport) = ReadViewport();
        var dialogs = ShownDialogs(globals);
        var blocked = HasManagedPanel(globals, "TradeFrame", "MailFrame", "MerchantFrame");
        var idle = new TrainerUi(session, viewport.Cursor, default, null, null, default, default, 0, blocked);
        if (blocked) return idle;
        var accept = Rectangle.Empty;
        if (dialogs.Length > 0)
        {
            var reject = idle with { Blocked = true };
            if (dialogs.Length != 1) return reject;
            var dialog = dialogs[0];
            var which = Get(dialog, "which");
            if (which.Kind != String || Text(which) != "CONFIRM_PROFESSION" ||
                Get(dialog, "acceptDelay").Kind != Nil || !ReadRect(Native(dialog)).Visible) return reject;
            for (var i = 1; i <= 4; i++)
            {
                var key = $"StaticPopup{i}";
                if (Get(globals, key).Address != dialog) continue;
                var yes = Field(globals, key + "Button1");
                if (!TrainerUi.ConfirmSkinning(Text(which), Label(dialog, "Text"), Label(yes, "Text"))) return reject;
                var (enabled, bit) = _merchantButtonEnabled ??= WowMerchantLayout.ResolveButtonEnabled(memory.Relative);
                if (!ButtonEnabled(Native(yes), enabled, bit, key + "Button1")) return reject;
                accept = VisibleFrame(viewport, Native(yes), key + "Button1");
                break;
            }
            if (accept.IsEmpty || !ShownDialogs(globals).SequenceEqual(dialogs)) return reject;
        }
        var frame = Get(globals, "ClassTrainerFrame");
        var panel = VisibleFrame(viewport, frame, "ClassTrainerFrame");
        if (panel.IsEmpty)
        {
            if (!accept.IsEmpty) return idle with { Blocked = true };
            var gossip = ReadGossipButton(globals, viewport, (option, _) =>
                NumberField(option, "icon") == 132058 && NumberField(option, "status") == 0, token);
            return idle with { Gossip = gossip.Button?.Bounds ?? default, Blocked = gossip.Open && gossip.Button is null };
        }
        ulong Field(ulong table, string name) => Table(Get(table, name));
        string Label(ulong table, string name) => ReadLabel(memory, Native(Field(table, name)));
        var title = Label(Field(frame.Address, "TitleContainer"), "TitleText");
        var skill = Field(frame.Address, "skillStepButton");
        var row = VisibleFrame(viewport, Native(skill), "skillStepButton");
        if (row.IsEmpty || !panel.Contains(row)) return idle with { Title = title };
        var lesson = Label(skill, "name");
        var cost = Integer(Get(Field(skill, "money"), "staticMoney"), 0, int.MaxValue);
        var button = Native(Field(frame.Address, "TrainButton"));
        var train = VisibleFrame(viewport, button, "TrainButton");
        var (offset, mask) = _merchantButtonEnabled ??= WowMerchantLayout.ResolveButtonEnabled(memory.Relative);
        if (!panel.Contains(train) || !ButtonEnabled(button, offset, mask, "TrainButton")) train = default;
        WowSkillMemory.Require(Get(globals, "ClassTrainerFrame") == frame && Label(skill, "name") == lesson &&
            VisibleFrame(viewport, frame, "ClassTrainerFrame") == panel, "训练窗口发生变化");
        return idle with { Accept = accept, Title = title, Lesson = lesson, Row = row, Train = train, Cost = cost ?? throw new IOException("未核实学费") };
    }
}

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<MerchantSellUi> KnifeShop = new("maintenance.knife_shop",
        (source, session, _, token) => ((IWowMerchantObservationSource)source).ObserveMerchantServices(session, MerchantServices.Knife, token));
    internal Task<MerchantSellUi?> ReadKnifeShopAsync(CancellationToken token) =>
        ReadServiceAsync(KnifeShop, ct => ReadAsync(KnifeShop, ct), token);

    private static readonly Channel<KnifeStock> Knife = new("maintenance.knife",
        (source, session, _, token) => ((ITrainerSource)source).ObserveKnife(session, token));
    private static readonly Channel<SkinningBook> Skinning = new("maintenance.skinning",
        (source, _, _, token) => ((ITrainerSource)source).ObserveSkinning(token));
    private static readonly Channel<TrainerUi> Trainer = new("maintenance.trainer",
        (source, session, _, token) => ((ITrainerSource)source).ObserveTrainer(session, token));

    internal Task<TrainerUi?> ReadTrainerAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(Trainer, session, token);

    private sealed record LessonProgress(bool KnifePending = false, bool TrainingPending = false, bool Accepted = false, bool Finished = false);
    private readonly Dictionary<Guid, LessonProgress> _lessons = [];
    private LessonProgress Progress(Guid player) => _lessons.TryGetValue(player, out var value) ? value :
        _lessons[player] = TradeStore?.Read<LessonProgress>($"skinning-{player:N}") ?? new();
    private void SaveLesson(Guid player, LessonProgress progress)
    {
        TradeStore?.Save($"skinning-{player:N}", progress);
        _lessons[player] = progress;
    }

    internal async Task<SkinningTraining?> CheckSkinningAsync(HuntWorld frame, CancellationToken token)
    {
        var session = frame.Session;
        if (frame.PlayerLevel is not >= 3) return null;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var player = session.Player;
            if (frame.PlayerLevel != 3 && !_lessons.ContainsKey(player) &&
                TradeStore?.Read<LessonProgress>($"skinning-{player:N}") is not { Finished: false }) return null;
            var progress = Progress(player);
            if (progress.Finished) return null;
            var bag = CaptureComplete(Knife, token);
            if (bag is null || _session != session) return null;
            var knife = bag.Present;
            if (progress.KnifePending && !knife)
            {
                logger.Warn("hunt.skinning.pending");
                return null;
            }
            var generation = _publicationGeneration;
            var book = CaptureComplete(Skinning, token);
            if (book is null || _session != session || generation != _publicationGeneration) return null;
            var known = book.Learned;
            if (progress.TrainingPending && !progress.Accepted && !known && knife &&
                CaptureComplete(Trainer, token) is { Apprentice: true, Accept.IsEmpty: false } popup && popup.Session == session)
                return new(true, false);
            if (progress.TrainingPending && !known)
            {
                logger.Warn("hunt.skinning.pending");
                return null;
            }
            SaveLesson(player, new(Finished: knife && known));
            return knife && known ? null : new(knife, known);
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> PurchaseKnifeAsync(MerchantSellUi ui, MerchantArrowButton button,
        Func<CancellationToken, Task> click, CancellationToken token)
    {
        var player = ui.Session.Player;
        WowSnapshotStamp before;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (button.Offer.EntryId != 7005 || HasPendingTrade() || Progress(player).KnifePending ||
                CaptureComplete(Knife, token) is not { } bag || _session != ui.Session) return false;
            if (bag.Present) return true;
            if (CaptureComplete(Wallet, token) is not { } cash || cash.Session != ui.Session ||
                cash.Copper < (ulong)button.Offer.Copper || !CanClick(KnifeShop, ui, button.Bounds,
                    c => c.ArrowButtons.Contains(button) ? button.Bounds : default, token)) return false;
            before = PublicationBoundary(Knife);
            SaveLesson(player, new(KnifePending: true));
            logger.Info("hunt.skinning.buy", new Dictionary<string, object?> { ["price"] = button.Offer.Copper });
            await click(token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        for (var i = 0; i < 50; i++)
        {
            await Task.Delay(150, token).ConfigureAwait(false);
            var next = await ReadPublishedAsync(Knife, token, after: before, expectedSession: ui.Session).ConfigureAwait(false);
            if (next is null) break;
            if (next.Value.Present)
            {
                SaveLesson(player, new());
                return true;
            }
            before = next.Stamp;
        }
        return false;
    }

    internal async Task<bool> TrainerActionAsync(TrainerUi expected, CampNpc npc, Rectangle target,
        Func<string, CancellationToken, Task> press, Func<CancellationToken, Task> click, CancellationToken token,
        bool close = false)
    {
        var session = expected.Session;
        WowSnapshotStamp before;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (HasPendingTrade() || _uiReloadInProgress ||
                CaptureComplete(MerchantInteractionTarget, token) is not { Alive: true } current ||
                current.Session != session || PathRecordingBuffer.Distance(current.Position, npc.Position) > MerchantInteraction.Reach ||
                CaptureComplete(MerchantCursor, token) is not { Held: MerchantCursorItem.Empty } cursor ||
                cursor.BlockingPopup && expected.Accept.IsEmpty ||
                cursor.Merchant != Guid.Empty || cursor.Session != session ||
                CaptureComplete(Trainer, token) is not { Blocked: false } ui || ui.Session != session ||
                ui != (expected with { Cursor = ui.Cursor }) || ui.Title != null && ui.Title != npc.Name) return false;
            if (current.Target != npc.ObjectId)
            {
                if (!ui.Open && CaptureMerchantFriendlyTarget(session, token) is { SelectFriendlyKey: { } select })
                    await press(select, token).ConfigureAwait(false);
                return false;
            }
            var accepting = !ui.Accept.IsEmpty;
            var pending = Progress(session.Player);
            if (accepting && (close || target != ui.Accept || !pending.TrainingPending || pending.Accepted)) return false;
            if (close && ui.Open) { await press("Escape", token).ConfigureAwait(false); return true; }
            if (!ui.Open) { await press(HuntWorld.InteractionKey, token).ConfigureAwait(false); return true; }
            if (target.IsEmpty || !target.Contains(ui.Cursor.Position)) return false;
            if (target == ui.Gossip || ui.Apprentice && target == ui.Row)
            {
                await click(token).ConfigureAwait(false);
                return true;
            }
            if (!ui.Apprentice || !accepting && (target != ui.Train || pending.TrainingPending) ||
                !accepting && (CaptureComplete(Knife, token) is not { Present: true } ||
                    CaptureComplete(Wallet, token) is not { } cash || cash.Copper < (ulong)ui.Cost) ||
                CaptureComplete(Skinning, token) is not { } book || _session != session || book.Learned ||
                CaptureComplete(Trainer, token) != ui) return false;
            before = PublicationBoundary(Skinning);
            SaveLesson(session.Player, new(TrainingPending: true, Accepted: accepting));
            logger.Info(accepting ? "hunt.skinning.accept" : "hunt.skinning.submit", new Dictionary<string, object?> { ["cost"] = ui.Cost });
            await click(token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(220, token).ConfigureAwait(false);
            if (expected.Accept.IsEmpty && await ReadTrainerAsync(session, token).ConfigureAwait(false) is { Accept.IsEmpty: false }) return false;
            var next = await ReadPublishedAsync(Skinning, token, after: before, expectedSession: session).ConfigureAwait(false);
            if (next is null) break;
            if (next.Value.Learned)
            {
                SaveLesson(session.Player, new(Finished: true));
                return true;
            }
            before = next.Stamp;
        }
        return false;
    }
}

