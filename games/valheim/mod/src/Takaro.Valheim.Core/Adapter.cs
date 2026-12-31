using System.Text.Json;
using System.Text.Json.Serialization;

namespace Takaro.Valheim.Core;

public interface IValheimTakaroAdapter
{
    Task<TakaroActionResult> TestReachabilityAsync(CancellationToken cancellationToken = default);
    Task<TakaroActionResult> GetPlayersAsync(CancellationToken cancellationToken = default);
    Task<TakaroActionResult> GetPlayerAsync(string identifier, CancellationToken cancellationToken = default);
    Task<TakaroActionResult> GetPlayerLocationAsync(string identifier, CancellationToken cancellationToken = default);
    Task<TakaroActionResult> GetPlayerInventoryAsync(string identifier, CancellationToken cancellationToken = default);
    Task<TakaroActionResult> GetPlayerProgressionAsync(string identifier, CancellationToken cancellationToken = default);
    Task<TakaroActionResult> GiveItemAsync(string identifier, string itemCode, int amount, string? quality, CancellationToken cancellationToken = default);
    Task<TakaroActionResult> SendMessageAsync(string message, string? recipientIdentifier, string? senderNameOverride, CancellationToken cancellationToken = default);
    Task<TakaroActionResult> ExecuteConsoleCommandAsync(string command, CancellationToken cancellationToken = default);
    Task<TakaroActionResult> ListItemsAsync(CancellationToken cancellationToken = default);
    Task<TakaroActionResult> ListEntitiesAsync(CancellationToken cancellationToken = default);
    Task<TakaroActionResult> ListLocationsAsync(CancellationToken cancellationToken = default);
    Task<TakaroActionResult> GetMapInfoAsync(CancellationToken cancellationToken = default);
    Task<TakaroActionResult> GetMapTileAsync(int x, int y, int z, CancellationToken cancellationToken = default);
    Task<TakaroActionResult> TeleportPlayerAsync(string identifier, TakaroPosition position, CancellationToken cancellationToken = default);
    Task<TakaroActionResult> KickPlayerAsync(string identifier, string? reason, CancellationToken cancellationToken = default);
    Task<TakaroActionResult> BanPlayerAsync(string identifier, string? reason, DateTimeOffset? expiresAt, CancellationToken cancellationToken = default);
    Task<TakaroActionResult> UnbanPlayerAsync(string identifier, CancellationToken cancellationToken = default);
    Task<TakaroActionResult> ListBansAsync(CancellationToken cancellationToken = default);
    Task<TakaroActionResult> ShutdownAsync(CancellationToken cancellationToken = default);
}

// An optional game-thread snapshot source. A null result means at least one online player
// has no current server observation, so the caller must not publish a partial batch.
public interface IValheimPositionSnapshotAdapter
{
    IReadOnlyList<PlayerPositionSample>? CaptureOnlinePositions();
}

public sealed record PlayerPositionSample(
    [property: JsonPropertyName("gameId")] string GameId,
    [property: JsonPropertyName("position")] TakaroPosition Position);

public static class TakaroActionNames
{
    public const string TestReachability = "testReachability";
    public const string GetPlayers = "getPlayers";
    public const string GetPlayer = "getPlayer";
    public const string GetPlayerLocation = "getPlayerLocation";
    public const string GetPlayerInventory = "getPlayerInventory";
    public const string GiveItem = "giveItem";
    public const string SendMessage = "sendMessage";
    public const string ExecuteConsoleCommand = "executeConsoleCommand";
    public const string ListItems = "listItems";
    public const string ListEntities = "listEntities";
    public const string ListLocations = "listLocations";
    public const string GetMapInfo = "getMapInfo";
    public const string GetMapTile = "getMapTile";
    public const string TeleportPlayer = "teleportPlayer";
    public const string KickPlayer = "kickPlayer";
    public const string BanPlayer = "banPlayer";
    public const string UnbanPlayer = "unbanPlayer";
    public const string ListBans = "listBans";
    public const string Shutdown = "shutdown";

    // Protocol version 1 only, served by the connector itself from the game.profile icon.
    public const string GetGameIcon = "getGameIcon";

    // Protocol version 1 only: Takaro polls it for each online player on every player sync.
    public const string GetPlayerProgression = "getPlayerProgression";

    public static IReadOnlyList<string> All { get; } =
    [
        TestReachability,
        GetPlayers,
        GetPlayer,
        GetPlayerLocation,
        GetPlayerInventory,
        GiveItem,
        SendMessage,
        ExecuteConsoleCommand,
        ListItems,
        ListEntities,
        ListLocations,
        GetMapInfo,
        GetMapTile,
        TeleportPlayer,
        KickPlayer,
        BanPlayer,
        UnbanPlayer,
        ListBans,
        Shutdown
    ];
}

public sealed record TakaroActionResult(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("payload")] object? Payload,
    [property: JsonPropertyName("errorCode")] string? ErrorCode,
    [property: JsonPropertyName("message")] string? Message)
{
    public static TakaroActionResult Ok(object? payload = null) => new(true, payload, null, null);

    public static TakaroActionResult Error(string errorCode, string message, object? payload = null) =>
        new(false, payload, errorCode, message);
}

public sealed record TakaroPosition(double X, double Y, double Z, string? Dimension = null);

public sealed class TakaroRequestDispatcher
{
    public const int MaximumSenderNameCharacters = 128;

    private readonly IValheimTakaroAdapter adapter;
    private readonly IMainThreadActionScheduler mainThreadActions;

    public TakaroRequestDispatcher(
        IValheimTakaroAdapter adapter,
        IMainThreadActionScheduler? mainThreadActions = null)
    {
        this.adapter = adapter;
        this.mainThreadActions = mainThreadActions ?? InlineMainThreadActionScheduler.Instance;
    }

    public async Task<TakaroActionResult> DispatchAsync(TakaroRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            // Reachability must answer even while the game loop is busy or frozen, so it
            // reads the adapter's published readiness instead of queueing for the main thread.
            if (request.Action == TakaroActionNames.TestReachability)
            {
                return await adapter.TestReachabilityAsync(cancellationToken).ConfigureAwait(false);
            }

            // Map actions read an immutable raster built earlier on the main thread. Tile
            // rendering is CPU work, so it stays off the game loop entirely.
            if (request.Action == TakaroActionNames.GetMapInfo)
            {
                return await adapter.GetMapInfoAsync(cancellationToken).ConfigureAwait(false);
            }

            if (request.Action == TakaroActionNames.GetMapTile)
            {
                var (x, y, z) = RequiredTile(request.Args);
                return await adapter.GetMapTileAsync(x, y, z, cancellationToken).ConfigureAwait(false);
            }

            // Polled for every player on every sync, so it reads the published cache and never
            // queues for the game loop.
            if (request.Action == TakaroActionNames.GetPlayerProgression)
            {
                return await adapter.GetPlayerProgressionAsync(RequiredIdentifier(request.Args), cancellationToken).ConfigureAwait(false);
            }

            return await mainThreadActions.ScheduleAsync(
                () => DispatchScheduled(request, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ArgumentException ex)
        {
            return TakaroActionResult.Error("invalid_args", ex.Message);
        }
        catch (Exception ex)
        {
            return TakaroActionResult.Error("action_failed", ex.Message);
        }
    }

    private TakaroActionResult DispatchScheduled(
        TakaroRequest request,
        CancellationToken cancellationToken)
    {
        return request.Action switch
        {
            TakaroActionNames.TestReachability => adapter.TestReachabilityAsync(cancellationToken).GetAwaiter().GetResult(),
            TakaroActionNames.GetPlayers => adapter.GetPlayersAsync(cancellationToken).GetAwaiter().GetResult(),
            TakaroActionNames.GetPlayer => adapter.GetPlayerAsync(RequiredIdentifier(request.Args), cancellationToken).GetAwaiter().GetResult(),
            TakaroActionNames.GetPlayerLocation => adapter.GetPlayerLocationAsync(RequiredIdentifier(request.Args), cancellationToken).GetAwaiter().GetResult(),
            TakaroActionNames.GetPlayerInventory => adapter.GetPlayerInventoryAsync(RequiredIdentifier(request.Args), cancellationToken).GetAwaiter().GetResult(),
            TakaroActionNames.GiveItem => adapter.GiveItemAsync(RequiredIdentifier(request.Args), RequiredItemCode(request.Args), OptionalPositiveInt(request.Args, "amount") ?? OptionalPositiveInt(request.Args, "quantity") ?? 1, OptionalString(request.Args, "quality"), cancellationToken).GetAwaiter().GetResult(),
            TakaroActionNames.SendMessage => adapter.SendMessageAsync(
                RequiredString(request.Args, "message"),
                OptionalRecipientIdentifier(request.Args),
                OptionalSenderNameOverride(request.Args),
                cancellationToken).GetAwaiter().GetResult(),
            TakaroActionNames.ExecuteConsoleCommand => adapter.ExecuteConsoleCommandAsync(RequiredString(request.Args, "command"), cancellationToken).GetAwaiter().GetResult(),
            TakaroActionNames.ListItems => adapter.ListItemsAsync(cancellationToken).GetAwaiter().GetResult(),
            TakaroActionNames.ListEntities => adapter.ListEntitiesAsync(cancellationToken).GetAwaiter().GetResult(),
            TakaroActionNames.ListLocations => adapter.ListLocationsAsync(cancellationToken).GetAwaiter().GetResult(),
            TakaroActionNames.TeleportPlayer => adapter.TeleportPlayerAsync(RequiredIdentifier(request.Args), RequiredPosition(request.Args), cancellationToken).GetAwaiter().GetResult(),
            TakaroActionNames.KickPlayer => NullPayloadOnSuccess(adapter.KickPlayerAsync(RequiredIdentifier(request.Args), OptionalString(request.Args, "reason"), cancellationToken).GetAwaiter().GetResult()),
            TakaroActionNames.BanPlayer => BanPlayer(request.Args, cancellationToken),
            TakaroActionNames.UnbanPlayer => NullPayloadOnSuccess(adapter.UnbanPlayerAsync(RequiredIdentifier(request.Args), cancellationToken).GetAwaiter().GetResult()),
            TakaroActionNames.ListBans => adapter.ListBansAsync(cancellationToken).GetAwaiter().GetResult(),
            TakaroActionNames.Shutdown => NullPayloadOnSuccess(adapter.ShutdownAsync(cancellationToken).GetAwaiter().GetResult()),
            _ => TakaroActionResult.Error("unsupported_action", $"Valheim connector does not support action '{request.Action}' yet.")
        };
    }

    private TakaroActionResult BanPlayer(JsonElement args, CancellationToken cancellationToken)
    {
        var identifier = RequiredIdentifier(args);
        var expiresAt = BanExpiry(args);
        if (expiresAt is { } end && end <= DateTimeOffset.UtcNow)
        {
            // To Takaro a ban past its end is valid but no longer in force: nothing to apply.
            return TakaroActionResult.Ok();
        }

        return NullPayloadOnSuccess(adapter.BanPlayerAsync(identifier, OptionalString(args, "reason"), expiresAt, cancellationToken).GetAwaiter().GetResult());
    }

    private static readonly System.Text.RegularExpressions.Regex Iso8601Shape = new(
        @"^\d{4}-\d{2}-\d{2}([T ]\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:?\d{2})?)?$");

    /// <summary>
    /// banPlayer's expiresAt: null when absent or null (a permanent ban), else the moment the ban
    /// ends. Anything else (not a string, empty, not an ISO 8601 date) is invalid, never permanent.
    /// </summary>
    public static DateTimeOffset? BanExpiry(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty("expiresAt", out var value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var text = value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
        // Only the ISO shape: DateTimeOffset.TryParse alone also takes "10:00" or "Jan 5".
        if (text is null
            || !Iso8601Shape.IsMatch(text)
            || !DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
        {
            throw new ArgumentException("expiresAt is not an ISO 8601 date.");
        }

        return parsed.ToUniversalTime();
    }

    private static string RequiredIdentifier(JsonElement args) =>
        OptionalIdentifier(args)
        ?? throw new ArgumentException("Expected one of gameId, platformId, steamId, or name.");

    private static TakaroActionResult NullPayloadOnSuccess(TakaroActionResult result) =>
        result.Success ? result with { Payload = null } : result;

    private static string? OptionalIdentifier(JsonElement args) =>
        OptionalString(args, "gameId")
        ?? OptionalString(args, "platformId")
        ?? OptionalString(args, "steamId")
        ?? OptionalString(args, "name")
        ?? OptionalNestedIdentifier(args, "player");

    private static string? OptionalRecipientIdentifier(JsonElement args)
    {
        if (args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty("opts", out var opts)
            && opts.ValueKind == JsonValueKind.Object
            && opts.TryGetProperty("recipient", out var recipient))
        {
            return OptionalIdentifier(recipient);
        }

        return OptionalNestedIdentifier(args, "recipient");
    }

    private static string? OptionalSenderNameOverride(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty("opts", out var opts)
            || opts.ValueKind != JsonValueKind.Object
            || !opts.TryGetProperty("senderNameOverride", out var sender))
        {
            return null;
        }

        if (sender.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException("Expected string argument 'opts.senderNameOverride'.");
        }

        var value = sender.GetString()?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (value!.Length > MaximumSenderNameCharacters)
        {
            throw new ArgumentException(
                $"Expected string argument 'opts.senderNameOverride' to contain at most {MaximumSenderNameCharacters} characters.");
        }

        return value;
    }

    private static string? OptionalNestedIdentifier(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(property, out var nested))
        {
            return null;
        }

        return OptionalIdentifier(nested);
    }

    private static string RequiredString(JsonElement args, string property) =>
        OptionalString(args, property) ?? throw new ArgumentException($"Expected string argument '{property}'.");

    private static string RequiredItemCode(JsonElement args) =>
        OptionalString(args, "item")
        ?? OptionalString(args, "itemId")
        ?? OptionalString(args, "code")
        ?? OptionalNestedString(args, "item", "code")
        ?? OptionalNestedString(args, "item", "id")
        ?? OptionalNestedString(args, "item", "name")
        ?? throw new ArgumentException("Expected one of item, itemId, code, or item.code.");

    private static TakaroPosition RequiredPosition(JsonElement args)
    {
        var source = args;
        if (args.ValueKind == JsonValueKind.Object)
        {
            if (args.TryGetProperty("position", out var position) && position.ValueKind == JsonValueKind.Object)
            {
                source = position;
            }
            else if (args.TryGetProperty("location", out var location) && location.ValueKind == JsonValueKind.Object)
            {
                source = location;
            }
        }

        return new TakaroPosition(
            RequiredNumber(source, "x"),
            RequiredNumber(source, "y"),
            RequiredNumber(source, "z"),
            OptionalString(source, "dimension"));
    }

    private static string? OptionalString(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty(property, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString()?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static string? OptionalNestedString(JsonElement args, string property, string nestedProperty)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty(property, out var nested)
            || nested.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return OptionalString(nested, nestedProperty);
    }

    private static int? OptionalPositiveInt(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty(property, out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
        {
            throw new ArgumentException($"Expected integer argument '{property}'.");
        }

        if (number <= 0)
        {
            throw new ArgumentException($"Expected positive integer argument '{property}'.");
        }

        if (number > GiveItemPolicy.MaxAmount)
        {
            throw new ArgumentException(
                $"Expected integer argument '{property}' to be at most {GiveItemPolicy.MaxAmount}.");
        }

        return number;
    }

    /// <summary>Takaro sends <c>{x, y, z}</c>; <c>zoom</c> is accepted for <c>z</c>.</summary>
    private static (int X, int Y, int Z) RequiredTile(JsonElement args) =>
        (RequiredInteger(args, "x"),
            RequiredInteger(args, "y"),
            OptionalInteger(args, "z") ?? OptionalInteger(args, "zoom")
                ?? throw new ArgumentException("Expected integer argument 'z'."));

    private static int RequiredInteger(JsonElement args, string property) =>
        OptionalInteger(args, property) ?? throw new ArgumentException($"Expected integer argument '{property}'.");

    private static int? OptionalInteger(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty(property, out var value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        throw new ArgumentException($"Expected integer argument '{property}'.");
    }

    private static double RequiredNumber(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty(property, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetDouble(out var number))
        {
            throw new ArgumentException($"Expected numeric argument '{property}'.");
        }

        return number;
    }
}
