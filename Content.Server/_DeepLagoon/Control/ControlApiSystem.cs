using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Apartments;
using Content.Server._DeepLagoon.DiscordLink;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Shared.CCVar;
using Robust.Server.ServerStatus;
using Robust.Shared.Asynchronous;
using Robust.Shared.Configuration;

namespace Content.Server._DeepLagoon.Control;

/// <summary>Private loopback capability for the SSH controller. Never accepts bot capability keys.</summary>
public sealed partial class ControlApiSystem : EntitySystem
{
    [Dependency] private IStatusHost _status = default!;
    [Dependency] private IConfigurationManager _config = default!;
    [Dependency] private ITaskManager _tasks = default!;
    private readonly SemaphoreSlim _gate = new(1, 1);
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public override void Initialize() { base.Initialize(); _status.AddHandler(Handle); }

    private async Task<bool> Handle(IStatusHandlerContext context)
    {
        const string prefix = "/deeplagoon/control/";
        var path = context.Url.AbsolutePath;
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return false;
        context.ResponseHeaders["Cache-Control"] = "no-store";
        var token = DiscordApiTokens.Recovery(_config.GetCVar(CCVars.AdminApiToken), _config.GetCVar(CCVars.DiscordLinkToken),
            [_config.GetCVar(CCVars.DiscordIdentityToken), _config.GetCVar(CCVars.DiscordModerationToken),
             _config.GetCVar(CCVars.DiscordCoinToken), _config.GetCVar(CCVars.DiscordSupporterToken)]);
        if (!IPAddress.IsLoopback(context.RemoteEndPoint.Address) || token.Length < 32 ||
            !context.RequestHeaders.TryGetValue("Authorization", out var auth) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(auth.ToString()), Encoding.UTF8.GetBytes("Bearer " + token)))
        { await context.RespondErrorAsync(HttpStatusCode.Unauthorized); return true; }
        if (context.RequestMethod != HttpMethod.Post)
        { await context.RespondErrorAsync(HttpStatusCode.MethodNotAllowed); return true; }
        if (path == prefix + "capabilities")
        { await context.RespondJsonAsync(new { version = 1, parking_online = true, apartment_catalog = true, private_loadouts = true, parking_compensation_snapshot_version = 2 }); return true; }
        if (!await _gate.WaitAsync(0))
        { await context.RespondJsonAsync(new { error = "Control занят предыдущим запросом; повторите позже" }, HttpStatusCode.TooManyRequests); return true; }
        try
        {
            using var body = new MemoryStream();
            var buffer = new byte[65536];
            int read;
            while ((read = await context.RequestBody.ReadAsync(buffer)) > 0)
            {
                if (body.Length + read > 8_000_000) throw new ArgumentException("Слишком большой запрос Control");
                body.Write(buffer, 0, read);
            }
            using var document = JsonDocument.Parse(body.ToArray());
            var request = document.RootElement.Clone();
            var completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            _tasks.RunOnMainThread(async () =>
            {
                try
                {
                    object result = path[prefix.Length..] switch
                    {
                        "capabilities" => new { version = 1, parking_online = true, apartment_catalog = true, private_loadouts = true, parking_compensation_snapshot_version = 2 },
                        "parking" => await EntityManager.System<ParkingSystem>().ControlMutation(request),
                        "private_loadouts" => await PrivateLoadouts(request),
                        "apartment_catalog" => await EntityManager.System<ApartmentSystem>().ControlCatalog(request),
                        _ => throw new ArgumentException("Неизвестный метод Control")
                    };
                    completion.TrySetResult(result);
                }
                catch (Exception error) { completion.TrySetException(error); }
            });
            await context.RespondJsonAsync(await completion.Task);
        }
        catch (Exception error)
        {
            var expected = error is ArgumentException or InvalidOperationException or JsonException or InvalidDataException;
            if (!expected) Log.Error($"Control request failed: {error}");
            await context.RespondJsonAsync(new { error = expected ? error.Message : "Операция Control не завершена; проверьте журнал сервера" },
                expected ? HttpStatusCode.Conflict : HttpStatusCode.InternalServerError);
        }
        finally { _gate.Release(); }
        return true;
    }

    public static byte[] Unpack(string encoded, int limit)
    {
        if (encoded.Length > 6_000_000) throw new ArgumentException("Слишком большой сжатый файл");
        using var source = new MemoryStream(Convert.FromBase64String(encoded));
        using var compressed = new ZLibStream(source, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[65536];
        int read;
        while ((read = compressed.Read(buffer)) > 0)
        {
            if (output.Length + read > limit) throw new ArgumentException("Распакованный файл слишком большой");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }
}
