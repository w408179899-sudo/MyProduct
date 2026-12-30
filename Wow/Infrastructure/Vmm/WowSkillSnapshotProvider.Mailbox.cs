using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<MailboxSurvey> MailboxObjects = new("maintenance.mail_objects",
        (source, session, _, token) => ((IWowMailboxObservationSource)source).ObserveMailboxes(session, token),
        (observed, previous) => new(observed.Value.Session, observed.Value.Objects.Concat(previous.Objects).DistinctBy(box => box.Id).ToArray()));
    private static readonly Channel<MailboxTarget> MailboxInteraction = new("maintenance.mail_interaction",
        (source, session, _, token) => ((IWowMailboxObservationSource)source).ObserveMailboxTarget(session, token));
    private static readonly Channel<MailboxWindow> MailboxWindow = new("maintenance.mail_window",
        (source, session, _, _) => ((IWowMailboxObservationSource)source).ObserveMailboxWindow(session));

    private (Guid Generation, MailboxWindow Window)? _lastLoggedMail;

    private void LogPublishedMailbox(PublishedWowSnapshot<MailboxWindow> publication)
    {
        var ui = publication.Value;
        var stamp = publication.Stamp;
        // Ignore mouse movement while tracking changes to the window and its controls.
        var state = (stamp.Generation, ui with { Cursor = default! });
        if (_lastLoggedMail == state) return;
        _lastLoggedMail = state;
        logger.Info("skill.snapshot.mail_window_state", new Dictionary<string, object?>
        {
            ["processId"] = ui.Session.ProcessId, ["sessionGeneration"] = stamp.Generation,
            ["snapshotVersion"] = stamp.Version, ["mailFrame"] = $"0x{ui.Frame:X}",
            ["open"] = ui.Open, ["blocked"] = ui.Blocked, ["loading"] = ui.Loading,
            ["collecting"] = ui.Collecting, ["inboxEmpty"] = ui.InboxEmpty, ["bounds"] = ui.Bounds.ToString(),
            ["openAllBounds"] = ui.OpenAll.ToString(), ["closeBounds"] = ui.Close.ToString()
        });
    }

    internal Task<MailboxSurvey> ReadMailboxSurveyAsync(CancellationToken token) => ReadAsync(MailboxObjects, token);

    internal Task<RoutePosition?> ReadPositionInSessionAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(Position, session, token);

    internal Task<MailboxSurvey?> ReadMailboxesAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(MailboxObjects, session, token);

    internal async Task<MailboxWindow?> ReadMailboxWindowAsync(SkillGameSession session, CancellationToken token, WowSnapshotStamp? after = null) =>
        (await ReadPublishedAsync(MailboxWindow, token, after: after, expectedSession: session).ConfigureAwait(false))?.Value;

    internal async Task<WowSnapshotStamp?> TryOpenMailboxAsync(SkillGameSession session, MailboxObject box,
        Func<CancellationToken, Task> send, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var target = CaptureComplete(MailboxInteraction, token);
            if (_session != session || target?.Session != session || !target.Alive || box.Id == Guid.Empty ||
                PathRecordingBuffer.Distance(box.Position, target.Position) > MailboxObject.Reach) return null;
            var boundary = PublicationBoundary(MailboxWindow);
            await send(token).ConfigureAwait(false);
            _lastLoggedMail = null;
            return boundary;
        }
        finally { _gate.Release(); }
    }

    internal async Task<WowSnapshotStamp?> TryClickMailboxAsync(MailboxWindow before, MailboxControl control,
        Func<CancellationToken, Task> send, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ui = CaptureComplete(MailboxWindow, token);
            var button = before.Button(control);
            if (_session != before.Session || ui is null || !SameMailbox(before, ui) || ui.Blocked || button.IsEmpty ||
                before.InboxEmpty.HasValue && ui.InboxEmpty != before.InboxEmpty ||
                ui.Button(control) != button || !button.Contains(ui.Cursor.Position)) return null;
            var boundary = PublicationBoundary(MailboxWindow);
            await send(token).ConfigureAwait(false);
            _lastLoggedMail = null;
            return boundary;
        }
        finally { _gate.Release(); }
    }

    internal static bool SameMailbox(MailboxWindow before, MailboxWindow current) =>
        current.Open && current.Frame == before.Frame && current.Session == before.Session && current.Bounds == before.Bounds;
}
