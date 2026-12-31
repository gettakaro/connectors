using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Takaro.Services;

namespace Takaro.WebSocket
{
    public class WebSocketArgs<T>
    {
        public static T Parse(object argsObject)
        {
            try
            {
                if (argsObject == null)
                    return default;

                if (argsObject is string argsString)
                {
                    return JsonConvert.DeserializeObject<T>(argsString);
                }

                if (argsObject is Newtonsoft.Json.Linq.JObject jObject)
                {
                    return jObject.ToObject<T>();
                }

                if (argsObject is Dictionary<string, object> dict)
                {
                    string json = JsonConvert.SerializeObject(dict);
                    return JsonConvert.DeserializeObject<T>(json);
                }

                return (T)Convert.ChangeType(argsObject, typeof(T));
            }
            catch (Exception ex)
            {
                LogService.Instance.Error($"Error parsing WebSocket args: {ex.Message}");
                return default;
            }
        }
    }

    public class TakaroPlayerReferenceArgs
    {
        public string GameId { get; set; }
    }

    public class TakaroGetItemIconsArgs
    {
        public List<string> Hashes { get; set; }
    }

    public class TakaroGiveItemArgs
    {
        public TakaroPlayerReference Player { get; set; }
        public string Item { get; set; }
        public int Amount { get; set; }
        public string Quality { get; set; }
    }

    public class TakaroExecuteCommandArgs
    {
        public string Command { get; set; }
    }

    public class TakaroSendMessageArgs
    {
        public string Message { get; set; }
        public TakaroSendMessageOptsArgs Opts { get; set; }
    }

    public class TakaroSendMessageOptsArgs
    {
        public TakaroSendMessageRecipientArgs Recipient { get; set; }
        public string SenderNameOverride { get; set; }
    }

    public class TakaroSendMessageRecipientArgs
    {
        public string GameId { get; set; }
    }

    public class TakaroPlayerReference
    {
        public string GameId { get; set; }
    }

    public class TakaroKickPlayerArgs
    {
        public TakaroPlayerReference Player { get; set; }
        public string Reason { get; set; }
    }

    /// <summary>
    /// Protocol v0 getMapTile arguments. Takaro sends {x, y, z}; "zoom" is
    /// accepted as an alias so a spec rename cannot silently degrade to zoom 0.
    /// </summary>
    public class TakaroMapTileArgs
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Z { get; set; }

        public int Zoom
        {
            get { return Z; }
            set { Z = value; }
        }
    }

    /// <summary>Protocol v1 getMapTile arguments: a tile of the declared pyramid.</summary>
    public class TakaroMapTileV1Args
    {
        public string Dimension { get; set; }
        public int? Zoom { get; set; }
        public int? X { get; set; }
        public int? Y { get; set; }
    }

    public class TakaroBanPlayerArgs
    {
        public TakaroPlayerReference Player { get; set; }
        public string Reason { get; set; }
        public string ExpiresAt { get; set; }
    }

    public class TakaroUnbanPlayerArgs
    {
        public string GameId { get; set; }
    }

    public class TakaroTeleportPlayerArgs
    {
        public TakaroPlayerReference Player { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
    }

    /// <summary>
    /// Parses incoming WebSocket messages and dispatches them to the read/action
    /// handlers. Runs on the WebSocket receive thread; reads are served from the
    /// state mirror, actions are awaited through the MainThreadDispatcher. The
    /// single error boundary here turns any handler exception into a protocol
    /// error response.
    /// </summary>
    public static class RequestRouter
    {
        /// <summary>
        /// Every action Dispatch answers. The Capability Manifest is derived from
        /// this list, so an action added to Dispatch must be added here too; the
        /// contract harness fails when the two disagree.
        /// </summary>
        public static readonly string[] SupportedActions =
        {
            "testReachability",
            "getPlayers",
            "getPlayer",
            "getPlayerLocation",
            "getPlayerInventory",
            "getPlayerProgression",
            "listItems",
            "listEntities",
            "listLocations",
            "getMapInfo",
            "getMapTile",
            "listBans",
            "giveItem",
            "executeConsoleCommand",
            "sendMessage",
            "kickPlayer",
            "banPlayer",
            "unbanPlayer",
            "teleportPlayer",
            "shutdown",
            "getGameIcon",
            ProtocolHandshake.GetItemIconsAction,
        };

        // Dates stay the text Takaro sent. Newtonsoft's default turns an ISO string
        // into a DateTime, and reading that back as a string drops its "Z", so a
        // ban's expiresAt was then read in the server's own time zone.
        private static readonly JsonSerializerSettings FrameSettings = new JsonSerializerSettings
        {
            DateParseHandling = DateParseHandling.None,
        };

        public static WebSocketMessage ParseFrame(string message)
        {
            return JsonConvert.DeserializeObject<WebSocketMessage>(message, FrameSettings);
        }

        public static void Route(string message)
        {
            string requestId = null;
            try
            {
                var webSocketMessage = ParseFrame(message);

                if (webSocketMessage == null)
                    return;

                if (webSocketMessage.Type == WebSocketMessage.MessageTypes.Error)
                {
                    string errorMessage = ProtocolDiagnostics.ExtractErrorMessage(
                        webSocketMessage.Payload
                    );
                    string correlation = string.IsNullOrEmpty(webSocketMessage.RequestId)
                        ? string.Empty
                        : $" ({webSocketMessage.RequestId})";
                    LogService.Instance.Warn($"Takaro protocol error{correlation}: {errorMessage}");
                    return;
                }

                if (webSocketMessage.Type != WebSocketMessage.MessageTypes.Request)
                    return;

                requestId = webSocketMessage.RequestId;
                if (string.IsNullOrEmpty(requestId))
                {
                    LogService.Instance.Warn("Received message without requestId");
                    return;
                }

                if (webSocketMessage.Payload == null)
                {
                    SendError(
                        requestId,
                        "Invalid or missing request payload",
                        ProtocolErrorCodes.InvalidArgs
                    );
                    return;
                }

                Dictionary<string, object> payloadDict =
                    webSocketMessage.Payload as Dictionary<string, object>;

                if (payloadDict == null)
                {
                    if (webSocketMessage.Payload is Newtonsoft.Json.Linq.JObject jObject)
                    {
                        payloadDict = jObject.ToObject<Dictionary<string, object>>();
                    }
                    else
                    {
                        LogService.Instance.Warn(
                            "Received message with payload that is not a dictionary"
                        );
                        SendError(
                            requestId,
                            "Invalid request payload",
                            ProtocolErrorCodes.InvalidArgs
                        );
                        return;
                    }
                }

                if (
                    !payloadDict.TryGetValue("action", out object actionValue)
                    || actionValue == null
                    || string.IsNullOrWhiteSpace(actionValue.ToString())
                )
                {
                    SendError(
                        requestId,
                        "Invalid or missing action",
                        ProtocolErrorCodes.InvalidArgs
                    );
                    return;
                }

                string action = actionValue.ToString();
                object args = payloadDict.ContainsKey("args") ? payloadDict["args"] : null;

                LogService.Instance.Debug($"Received WebSocket request '{action}' ({requestId})");

                _ = Dispatch(action, requestId, args);
            }
            catch (Exception ex)
            {
                LogService.Instance.Error($"Error handling WebSocket message: {ex.Message}");
                Log.Exception(ex);
                if (!string.IsNullOrEmpty(requestId))
                    SendError(requestId, "Failed to handle request", ProtocolErrorCodes.Internal);
            }
        }

        private static async Task Dispatch(string action, string requestId, object args)
        {
            try
            {
                switch (action)
                {
                    case "testReachability":
                        ReadHandlers.TestReachability(requestId);
                        break;
                    case "getPlayers":
                        ReadHandlers.GetPlayers(requestId);
                        break;
                    case "getPlayer":
                    {
                        if (!TryGetPlayerGameId(requestId, args, out string gameId))
                            return;
                        ReadHandlers.GetPlayer(requestId, gameId);
                        break;
                    }
                    case "getPlayerLocation":
                    {
                        if (!TryGetPlayerGameId(requestId, args, out string gameId))
                            return;
                        ReadHandlers.GetPlayerLocation(requestId, gameId);
                        break;
                    }
                    case "getPlayerInventory":
                    {
                        if (!TryGetPlayerGameId(requestId, args, out string gameId))
                            return;
                        ReadHandlers.GetPlayerInventory(requestId, gameId);
                        break;
                    }
                    case "getPlayerProgression":
                    {
                        if (!TryGetPlayerGameId(requestId, args, out string gameId))
                            return;
                        ReadHandlers.GetPlayerProgression(requestId, gameId);
                        break;
                    }
                    case "listItems":
                        ReadHandlers.ListItems(requestId);
                        break;
                    case "listEntities":
                        ReadHandlers.ListEntities(requestId);
                        break;
                    case "listLocations":
                        ReadHandlers.ListLocations(requestId);
                        break;
                    case "getMapInfo":
                        ReadHandlers.GetMapInfo(requestId);
                        break;
                    case "getMapTile":
                    {
                        if (WebSocketTransport.Instance.ProtocolVersion >= 1)
                        {
                            RouteMapTileV1(requestId, args);
                            break;
                        }
                        TakaroMapTileArgs tileArgs = WebSocketArgs<TakaroMapTileArgs>.Parse(args);
                        if (tileArgs == null)
                        {
                            SendError(
                                requestId,
                                "Invalid or missing map tile parameters",
                                ProtocolErrorCodes.InvalidArgs
                            );
                            return;
                        }
                        ReadHandlers.GetMapTile(requestId, tileArgs.X, tileArgs.Y, tileArgs.Z);
                        break;
                    }
                    case "listBans":
                        ReadHandlers.ListBans(requestId);
                        break;
                    case "giveItem":
                        await ActionHandlers.GiveItem(
                            requestId,
                            WebSocketArgs<TakaroGiveItemArgs>.Parse(args)
                        );
                        break;
                    case "executeConsoleCommand":
                        await ActionHandlers.ExecuteCommand(
                            requestId,
                            WebSocketArgs<TakaroExecuteCommandArgs>.Parse(args)
                        );
                        break;
                    case "sendMessage":
                        await ActionHandlers.SendChatMessage(
                            requestId,
                            WebSocketArgs<TakaroSendMessageArgs>.Parse(args)
                        );
                        break;
                    case "kickPlayer":
                        await ActionHandlers.KickPlayer(
                            requestId,
                            WebSocketArgs<TakaroKickPlayerArgs>.Parse(args)
                        );
                        break;
                    case "banPlayer":
                        await ActionHandlers.BanPlayer(
                            requestId,
                            WebSocketArgs<TakaroBanPlayerArgs>.Parse(args)
                        );
                        break;
                    case "unbanPlayer":
                        await ActionHandlers.UnbanPlayer(
                            requestId,
                            WebSocketArgs<TakaroUnbanPlayerArgs>.Parse(args)
                        );
                        break;
                    case "teleportPlayer":
                        await ActionHandlers.TeleportPlayer(
                            requestId,
                            WebSocketArgs<TakaroTeleportPlayerArgs>.Parse(args)
                        );
                        break;
                    case "shutdown":
                        await ActionHandlers.Shutdown(requestId);
                        break;
                    case "getGameIcon":
                        ReadHandlers.GetGameIcon(requestId);
                        break;
                    case ProtocolHandshake.GetItemIconsAction:
                        ReadHandlers.GetItemIcons(
                            requestId,
                            WebSocketArgs<TakaroGetItemIconsArgs>.Parse(args)
                        );
                        break;
                    default:
                        LogService.Instance.Warn($"Unknown message type: {action}");
                        SendError(
                            requestId,
                            $"Unknown message type: {action}",
                            ProtocolErrorCodes.Unsupported
                        );
                        break;
                }
            }
            catch (Exception ex)
            {
                LogService.Instance.Error($"Error processing '{action}': {ex.Message}");
                Log.Exception(ex);
                SendError(requestId, ex.Message, ProtocolErrorCodes.Internal);
            }
        }

        private static void RouteMapTileV1(string requestId, object args)
        {
            TakaroMapTileV1Args tile = WebSocketArgs<TakaroMapTileV1Args>.Parse(args);
            if (
                tile == null
                || string.IsNullOrEmpty(tile.Dimension)
                || tile.Zoom == null
                || tile.X == null
                || tile.Y == null
            )
            {
                SendError(
                    requestId,
                    "getMapTile takes { dimension, zoom, x, y }",
                    ProtocolErrorCodes.InvalidArgs
                );
                return;
            }
            ReadHandlers.GetMapTileV1(
                requestId,
                tile.Dimension,
                tile.Zoom.Value,
                tile.X.Value,
                tile.Y.Value
            );
        }

        private static bool TryGetPlayerGameId(string requestId, object args, out string gameId)
        {
            TakaroPlayerReferenceArgs playerArgs = WebSocketArgs<TakaroPlayerReferenceArgs>.Parse(
                args
            );
            gameId = playerArgs?.GameId;
            if (!string.IsNullOrEmpty(gameId))
                return true;

            SendError(
                requestId,
                "Invalid or missing gameId parameter",
                ProtocolErrorCodes.InvalidArgs
            );
            return false;
        }

        private static void SendError(string requestId, string errorMessage, string code)
        {
            WebSocketTransport.Instance.SendErrorResponse(requestId, errorMessage, code);
        }
    }
}
