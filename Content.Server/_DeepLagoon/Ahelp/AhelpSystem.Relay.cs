using System.Buffers;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.DiscordLink;
using Content.Server.GameTicking;
using Content.Shared._DeepLagoon.Ahelp;
using Content.Shared.CCVar;
using Robust.Server.ServerStatus;
using Robust.Shared.Asynchronous;

namespace Content.Server._DeepLagoon.Ahelp;

public sealed partial class AhelpSystem
{
    [Dependency] private IStatusHost _status = default!;
    [Dependency] private ITaskManager _tasks = default!;
    [Dependency] private DiscordLinkSystem _identity = default!;
    private readonly SemaphoreSlim _relaySlots = new(2);
    private readonly SemaphoreSlim _relayPendingSlot = new(1);
    private readonly SemaphoreSlim _relayMediaPendingSlot = new(1);
    private readonly SemaphoreSlim _relayImageEncoders = new(2);
    private TaskCompletionSource _relayChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly JsonSerializerOptions RelayJson = new(JsonSerializerDefaults.Web);

    private sealed record RelayRequest(string Action, Guid Ticket = default, long Event = 0, string Discord = "",
        string Request = "", bool AdminRole = false, bool Staff = false, string Text = "", string File = "",
        byte[]? Data = null, bool Drain = false, bool Wait = false, string Media = "", bool Active = true,
        int Part = 0, long Start = 0, long End = 0, bool Mentor = false, long Assignment = 0,
        string[]? Mentors = null, string[]? Leads = null, long ReviewReply = 0);

    private void RegisterRelay() => _status.AddHandler(HandleRelay);

    private async Task<bool> HandleRelay(IStatusHandlerContext context)
    {
        if (context.Url.AbsolutePath != "/deeplagoon/ahelp")
            return false;
        context.ResponseHeaders["Cache-Control"] = "no-store";
        var token = _config.GetCVar(CCVars.AhelpBotToken);
        if (!Enabled || !IPAddress.IsLoopback(context.RemoteEndPoint.Address) || context.RequestMethod != HttpMethod.Post ||
            token.Length < 32 || !context.RequestHeaders.TryGetValue("Authorization", out var header) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(header.ToString()), Encoding.UTF8.GetBytes("Bearer " + token)))
        {
            await RespondRelayAsync(context, code: HttpStatusCode.Unauthorized);
            return true;
        }
        if (!await _relaySlots.WaitAsync(0))
        {
            await RespondRelayAsync(context, new { error = "busy" }, HttpStatusCode.TooManyRequests);
            return true;
        }
        var reading = true;
        try
        {
            RelayRequest? request;
            var buffer = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                using var payload = new MemoryStream();
                int count;
                while ((count = await context.RequestBody.ReadAsync(buffer.AsMemory(0, 65536))) != 0)
                {
                    if (payload.Length + count > (AhelpLimits.Image + 2L) / 3 * 4 + 8192)
                    {
                        await RespondRelayAsync(context, code: HttpStatusCode.RequestEntityTooLarge);
                        return true;
                    }
                    payload.Write(buffer, 0, count);
                }

                request = JsonSerializer.Deserialize<RelayRequest>(payload.GetBuffer().AsSpan(0, (int) payload.Length), RelayJson);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
            if (request is null || request.Text == null || request.File == null || request.Discord == null || request.Request == null ||
                request.Text.Length > AhelpLimits.Text || request.File.Length > 250 || request.Data?.Length > AhelpLimits.Image ||
                request.Part is < 0 or > 64 || request.Part > 0 && (request.Action != "send" || request.Media != "" || request.Data != null))
            {
                await RespondRelayAsync(context, new { error = "invalid_request" }, HttpStatusCode.BadRequest);
                return true;
            }

            object result;
            if (request.Action is "pending" or "pending-media")
            {
                reading = false;
                _relaySlots.Release();
                var media = request.Action == "pending-media";
                var slot = media ? _relayMediaPendingSlot : _relayPendingSlot;
                if (request.Wait && !await slot.WaitAsync(0))
                {
                    await RespondRelayAsync(context, new { error = "busy" }, HttpStatusCode.TooManyRequests);
                    return true;
                }
                try
                {
                    var batch = await WaitForRelayEvents(media, request.Wait, request.Mentor);
                    result = new { events = batch.Events, round = batch.Round, activeTickets = batch.Tickets,
                        mediaQueue = true, mediaPlaceholders = true, textParts = true, typing = true };
                }
                finally { if (request.Wait) slot.Release(); }
            }
            else if (request.Action == "discord-image" && request.Event > 0)
            {
                reading = false;
                _relaySlots.Release();
                if (!await _relayImageEncoders.WaitAsync(0))
                {
                    await RespondRelayAsync(context, new { error = "busy" }, HttpStatusCode.TooManyRequests);
                    return true;
                }
                try
                {
                    var attachment = await Task.Run(() => Store.ReadAttachment(request.Event, Guid.Empty, true, true) is { } original
                        ? AhelpImage.DiscordPreview(original)
                        : null);
                    result = new { attachment };
                }
                finally { _relayImageEncoders.Release(); }
            }
            else
                result = await RelayOnMainThread(() => Relay(request));
            await RespondRelayAsync(context, JsonSerializer.SerializeToElement(result, RelayJson));
        }
        catch (JsonException)
        {
            await RespondRelayAsync(context, new { error = "invalid_request" }, HttpStatusCode.BadRequest);
        }
        catch (Exception ex)
        {
            Log.Error($"Ahelp relay failed: {Content.Server._DeepLagoon.Diagnostics.ExceptionDiagnostics.Describe(ex)}");
            await RespondRelayAsync(context, new { error = "unavailable" }, HttpStatusCode.ServiceUnavailable);
        }
        finally { if (reading) _relaySlots.Release(); }
        return true;
    }

    private static async Task RespondRelayAsync(IStatusHandlerContext context, object? payload = null,
        HttpStatusCode code = HttpStatusCode.OK)
    {
        try
        {
            if (payload == null)
                await context.RespondErrorAsync(code);
            else
                await context.RespondJsonAsync(payload, code);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode is
            32 or 64 or 104 or 995 or 10053 or 10054 or unchecked((int) 0x80131620))
        {
            // The long-poll consumer disconnected. Do not attempt another response on the broken stream.
            // Relay events remain pending until the separate, explicit ACK request arrives.
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
    }

    private void NotifyRelay()
    {
        Interlocked.Exchange(ref _relayChanged,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    private async Task<AhelpStore.RelayState> WaitForRelayEvents(bool media, bool wait, bool mentor)
    {
        // Observe the signal before reading so an insert between the two cannot be missed.
        var signal = Volatile.Read(ref _relayChanged).Task;
        await _roundCleanup;
        var events = await Task.Run(() => Store.RelayBatch(media, Now, mentor));
        if (!wait || events.Events.Length > 0)
            return events;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(media ? 1 : 4));
        try { await signal.WaitAsync(timeout.Token); }
        catch (OperationCanceledException) { }
        await _roundCleanup;
        return await Task.Run(() => Store.RelayBatch(media, Now, mentor));
    }

    private Task<object> RelayOnMainThread(Func<Task<object>> action)
    {
        var completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        _tasks.RunOnMainThread(async () =>
        {
            try { completion.SetResult(await action()); }
            catch (Exception ex) { completion.SetException(ex); }
        });
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(45));
    }

    private async Task<object> Relay(RelayRequest request)
    {
        var generation = Volatile.Read(ref _roundGeneration);
        await _roundCleanup;
        if (generation != Volatile.Read(ref _roundGeneration))
            return new { error = "round_changed" };
        switch (request.Action)
        {
            case "mentor-sync":
                return await SyncMentors(request);
            case "mentor-eligibility" when ulong.TryParse(request.Discord, out _):
                return await MentorEligibility(request.Discord);
            case "work-statistics":
                if (request.Start < 0 || request.End <= request.Start || request.End > 253402300800 || request.End - request.Start > 370L * 86400)
                    return new { error = "invalid_request" };
                var work = await Task.Run(() => Store.ReadWorkStatistics(request.Start, request.End));
                var workRows = work.Counts.Select(row => new { discord = _identity.AhelpDiscordId(row.Author), row.Resolved, row.Rejected }).ToArray();
                return new { version = 1, work.TrackingSince, start = request.Start, end = request.End,
                    counts = workRows.Where(row => row.discord != null).GroupBy(row => row.discord)
                        .Select(group => new { discord = group.Key, resolved = group.Sum(row => row.Resolved), rejected = group.Sum(row => row.Rejected) }).ToArray(),
                    unlinked = workRows.Where(row => row.discord == null).Sum(row => row.Resolved + row.Rejected) };
            case "typing-state":
                PruneTyping();
                return new { round = _roundEpoch, typing = _typing.Values.Where(entry => !entry.Discord)
                    .Select(entry => new { ticket = entry.Ticket.Id, staff = entry.Staff }).Distinct().ToArray() };
            case "ack" when request.Event > 0:
                await Task.Run(() => Store.Ack(request.Event, true, 0));
                return new { ok = true };
            case "defer" when request.Event > 0:
                await Task.Run(() => Store.Ack(request.Event, false, Now + 5));
                return new { ok = true };
            case "queue-media" when request.Event > 0:
                await Task.Run(() => Store.QueueMedia(request.Event));
                NotifyRelay();
                return new { ok = true };
            case "ack-media" when request.Event > 0:
                await Task.Run(() => Store.AckMedia(request.Event, true, 0));
                NotifyRelay();
                return new { ok = true };
            case "defer-media" when request.Event > 0:
                await Task.Run(() => Store.AckMedia(request.Event, false, Now + 1));
                return new { ok = true };
            case "reserve":
                return new { ok = await Task.Run(() => Store.Reserve(request.Ticket)) };
            case "attachment" when request.Event > 0:
                return new { attachment = await Task.Run(() => Store.ReadAttachment(request.Event, Guid.Empty, true, true)) };
            case "ticket":
                var current = await Task.Run(() => Store.Get(request.Ticket));
                var author = current == null ? null : _identity.AhelpDiscordId(current.Player);
                var assignee = current?.Assignee is { } id ? _identity.AhelpDiscordId(id) : null;
                return new { ticket = current, author, assignee };
            case "complete":
                Publish(await Task.Run(() => Store.Complete(request.Ticket, Now, request.Event)));
                return new { ok = true };
        }

        ulong operation = 0;
        if (request.Ticket == Guid.Empty || !ulong.TryParse(request.Discord, out var discord) || discord == 0 ||
            request.Action != "typing" && (!ulong.TryParse(request.Request, out operation) || operation == 0))
            return new { error = "invalid_request" };
        var ticket = await Task.Run(() => Store.Get(request.Ticket));
        if (ticket == null)
            return new { error = "missing" };
        var identity = _identity.AhelpIdentity(request.Discord);
        if (identity == null)
            return new { error = "not_linked" };
        var (uid, name) = identity.Value;
        var authorIdentity = _identity.AhelpDiscordId(ticket.Player) == request.Discord;
        var assigneeIdentity = ticket.Assignee is { } assigned && _identity.AhelpDiscordId(assigned) == request.Discord;
        if (authorIdentity)
            uid = ticket.Player;
        else if (assigneeIdentity)
            uid = ticket.Assignee!.Value;
        var access = ticket.Mentor && request.AdminRole ? await AccessFor(uid) : MentorAccess.None;
        var admin = !ticket.Mentor && request.AdminRole && await CanHelpOffline(uid);
        if (!ticket.Mentor && request.AdminRole && !admin)
        {
            foreach (var candidate in _identity.AhelpUserIds(request.Discord))
            {
                if (!await CanHelpOffline(candidate)) continue;
                if (!authorIdentity && !assigneeIdentity) uid = candidate;
                admin = true;
                break;
            }
        }
        if (!ticket.Mentor && request.AdminRole && !admin && uid != ticket.Player)
            return new { error = "not_staff" };
        if (request.Action == "typing")
        {
            if (generation != Volatile.Read(ref _roundGeneration)) return new { error = "round_changed" };
            if (!CanType(ticket, uid, ticket.Mentor ? access != MentorAccess.None : admin, request.Staff)) return new { error = "forbidden" };
            SetTyping(ticket, uid, name, request.Staff, discord: true, request.Active);
            return new { error = "" };
        }
        AhelpStore.Result result;
        var origin = $"discord:{discord}:{operation}" + (request.Part == 0 ? "" : $":part:{request.Part}");
        if (ticket.Mentor && request.Action != "send")
        {
            var mentorAction = request.Action switch
            {
                "claim" => AhelpAction.Claim,
                "accept" => AhelpAction.Accept,
                "release" => AhelpAction.Release,
                "escalate" => AhelpAction.Escalate,
                "close" => AhelpAction.Close,
                "finish" => AhelpAction.Resolve,
                "reviewpay" => AhelpAction.ReviewPay,
                "reviewclose" => AhelpAction.ReviewClose,
                "suspend" => AhelpAction.Suspend,
                "reassign" => AhelpAction.Reassign,
                "forward" => AhelpAction.Forward,
                _ => (AhelpAction?) null,
            };
            if (mentorAction == null) return new { error = "invalid_request" };
            result = await MentorAction(ticket.Id, uid, name, access, mentorAction.Value, request.Text.Trim(), origin, request.Assignment,
                fromDiscord: true, reviewReply: request.ReviewReply);
        }
        else if (request.Action == "send")
        {
            if (ticket.Mentor && (request.Staff || uid != ticket.Player && (uid != ticket.Assignee || access == MentorAccess.None)))
                return new { error = "forbidden" };
            var text = request.Text;
            if (request.Media is not ("" or "loading" or "ready" or "failed"))
                return new { error = "invalid_request" };
            if (request.Media is "ready" or "failed")
            {
                // A completion may only replace a reservation made by this Discord account.
                var pending = await Task.Run(() => Store.GetEvent(origin));
                if (pending == null || pending.Ticket.Id != ticket.Id ||
                    pending.Line.Mime != AhelpLimits.Loading && pending.Line.Mime != AhelpLimits.Failed)
                    return new { error = pending == null ? "missing" : "", ticket };
                AhelpStore.Attachment? completed = null;
                if (request.Media == "ready" && request.Data != null)
                {
                    try { completed = await Task.Run(() => AhelpImage.Read(request.File, request.Data)); }
                    catch (Exception ex) { Log.Debug($"Rejected Discord ahelp image: {Content.Server._DeepLagoon.Diagnostics.ExceptionDiagnostics.Describe(ex)}"); }
                }
                result = await Task.Run(() => Store.CompleteAttachment(origin, completed));
                if (generation != Volatile.Read(ref _roundGeneration)) return new { error = "round_changed" };
                Publish(result, sound: false);
                return new { error = request.Media == "ready" && completed == null ? "invalid_image" : result.Error, ticket };
            }
            if (text.Length == 0 && request.Data == null && request.Media != "loading")
                return new { error = "invalid_request" };
            AhelpStore.Attachment? image;
            try { image = request.Media == "loading" ? new AhelpStore.Attachment(request.File, AhelpLimits.Loading, []) :
                request.Data == null ? null : await Task.Run(() => AhelpImage.Read(request.File, request.Data)); }
            catch (Exception ex)
            {
                Log.Debug($"Rejected Discord ahelp image: {Content.Server._DeepLagoon.Diagnostics.ExceptionDiagnostics.Describe(ex)}");
                return new { error = "invalid_image" };
            }
            var roundNumber = EntityManager.System<GameTicker>().RoundId;
            result = await Task.Run(() => Store.Send(ticket.Id, ticket.Player, ticket.PlayerName, uid, name, admin,
                request.Staff, text, origin, Now, image, request.Drain, roundNumber: roundNumber, mentor: ticket.Mentor, access: access, discord: true));
        }
        else
        {
            if (!admin && (request.Action != "close" || uid != ticket.Player))
                return new { error = "forbidden" };
            var action = request.Action switch
            {
                "claim" => AhelpAction.Claim,
                "resolve" => AhelpAction.Resolve,
                "reject" => AhelpAction.Reject,
                "close" => AhelpAction.Close,
                _ => (AhelpAction?) null,
            };
            if (action == null)
                return new { error = "invalid_request" };
            result = request.Action == "close" && uid == ticket.Player
                ? await Task.Run(() => Store.CloseByPlayer(ticket.Id, uid, name, origin, Now))
                : await Task.Run(() => Store.Change(ticket.Id, uid, name, action.Value, request.Text.Trim(), origin, Now));
        }
        if (generation != Volatile.Read(ref _roundGeneration)) return new { error = "round_changed" };
        Publish(result);
        if (request.Action == "forward" && result.Applied)
            Publish(new AhelpStore.Result("", await Task.Run(() => Store.GetEvent($"forward:{request.Ticket}")), true));
        if (result.Error.Length > 0)
            Log.Warning($"Ahelp Discord action={request.Action} ticket={ticket.Number} request={operation} rejected: {result.Error}");
        var updated = await Task.Run(() => Store.Get(request.Ticket));
        return new { error = result.Error, ticket = updated };
    }
}
