using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Takaro.Services;
using UnityEngine;

namespace Takaro.WebSocket
{
    /// <summary>
    /// Action requests mutate game state, so their bodies run on the game main
    /// thread via the MainThreadDispatcher and are awaited from the WebSocket
    /// thread. Exceptions propagate to the RequestRouter error boundary.
    /// </summary>
    public static class ActionHandlers
    {
        public static async Task GiveItem(string requestId, TakaroGiveItemArgs args)
        {
            await GiveItemHandler.Handle(requestId, args);
        }

        public static async Task SendChatMessage(string requestId, TakaroSendMessageArgs args)
        {
            if (args == null || string.IsNullOrEmpty(args.Message))
            {
                SendError(
                    requestId,
                    "Invalid or missing parameters",
                    ProtocolErrorCodes.InvalidArgs
                );
                return;
            }

            await MainThreadDispatcher.Instance.Run(() =>
            {
                string senderNameOverride = args.Opts == null ? null : args.Opts.SenderNameOverride;
                TakaroSendMessageRecipientArgs recipient =
                    args.Opts == null ? null : args.Opts.Recipient;

                // If a GameId is provided, send the message to that player as a whisper
                if (recipient != null && recipient.GameId != null)
                {
                    ClientInfo cInfo = Shared.GetClientInfoFromGameId(recipient.GameId);
                    if (cInfo == null)
                    {
                        SendError(requestId, "Player not found", ProtocolErrorCodes.NotFound);
                        return;
                    }

                    ServerChat.SendWhisper(cInfo, args.Message, senderNameOverride);
                }
                else
                {
                    ServerChat.SendGlobal(args.Message, senderNameOverride);
                }

                Send(WebSocketMessage.CreateResponse(requestId, null));
            });
        }

        public static async Task ExecuteCommand(string requestId, TakaroExecuteCommandArgs args)
        {
            if (args == null || string.IsNullOrEmpty(args.Command))
            {
                SendError(requestId, "Invalid or missing command", ProtocolErrorCodes.InvalidArgs);
                return;
            }

            var tcs = new TaskCompletionSource<string>();
            var cr = new CommandResult(args.Command, tcs);
            SdtdConsole.Instance.ExecuteAsync(args.Command, cr);
            string result = await tcs.Task;
            ConsoleCommandOutcome outcome = ConsoleCommandOutcome.FromRawResult(result);
            var payload = new Dictionary<string, object>
            {
                { "rawResult", outcome.RawResult },
                { "success", outcome.Success },
            };
            if (!outcome.Success)
                payload["errorMessage"] = outcome.ErrorMessage;

            Send(
                WebSocketMessage.Create(WebSocketMessage.MessageTypes.Response, payload, requestId)
            );
        }

        public static async Task KickPlayer(string requestId, TakaroKickPlayerArgs args)
        {
            if (args == null || args.Player == null || string.IsNullOrEmpty(args.Player.GameId))
            {
                SendError(
                    requestId,
                    "Invalid or missing gameId parameter",
                    ProtocolErrorCodes.InvalidArgs
                );
                return;
            }

            string kickReason = string.IsNullOrEmpty(args.Reason) ? "Kicked by admin" : args.Reason;

            await MainThreadDispatcher.Instance.Run(() =>
            {
                ClientInfo cInfo = Shared.GetClientInfoFromGameId(args.Player.GameId);
                if (cInfo == null)
                {
                    SendError(requestId, "Player not found", ProtocolErrorCodes.NotFound);
                    return;
                }

                var kickData = new GameUtils.KickPlayerData(
                    GameUtils.EKickReason.ManualKick,
                    0,
                    default(DateTime),
                    kickReason
                );
                GameUtils.KickPlayerForClientInfo(cInfo, kickData);

                LogService.Instance.Debug(
                    $"Kicked player {cInfo.playerName} ({args.Player.GameId}): {kickReason}"
                );

                Send(WebSocketMessage.CreateResponse(requestId, null));
            });
        }

        public static async Task BanPlayer(string requestId, TakaroBanPlayerArgs args)
        {
            if (args == null || args.Player == null || !BanIdentity.IsEosGameId(args.Player.GameId))
            {
                SendError(
                    requestId,
                    "Invalid or missing gameId parameter: expected an EOS id",
                    ProtocolErrorCodes.InvalidArgs
                );
                return;
            }

            await MainThreadDispatcher.Instance.Run(() =>
            {
                ClientInfo cInfo = Shared.GetClientInfoFromGameId(args.Player.GameId);

                PlatformUserIdentifierAbs userId = PlatformUserIdentifierAbs.FromCombinedString(
                    $"EOS_{args.Player.GameId}"
                );
                PersistentPlayerList playerList = GameManager.Instance.GetPersistentPlayerList();
                // Null for a player who never joined this server. Takaro pushes global bans
                // to every server, so the ban is still stored under the EOS id and the game
                // refuses the player on their first join.
                PersistentPlayerData playerData = playerList.GetPlayerData(userId);

                string playerName = playerData?.PlayerName.playerName.Text ?? "(not seen here)";
                string banReason = string.IsNullOrEmpty(args.Reason)
                    ? "Banned by admin"
                    : args.Reason;

                // Only an absent or null expiresAt is a permanent ban; anything else
                // must be a readable future date.
                bool isTimedBan = args.ExpiresAt != null;
                DateTime banUntil = DateTime.MaxValue;
                if (isTimedBan)
                {
                    if (
                        !BanExpiry.TryCreateGameDeadline(
                            args.ExpiresAt,
                            DateTimeOffset.UtcNow,
                            TimeZoneInfo.Local,
                            out banUntil,
                            out string expiryError
                        )
                    )
                    {
                        SendError(requestId, expiryError, ProtocolErrorCodes.InvalidArgs);
                        return;
                    }
                }

                bool banSuccess = false;
                string banMethod = "";

                // Timed bans must use AdminTools.Blacklist (BlockedPlayerList has no
                // expiration); permanent bans prefer the platform BlockedPlayerList.
                if (isTimedBan)
                {
                    AddBanKeepingStaff(userId, banUntil, banReason);

                    if (
                        !GameManager.Instance.adminTools.Blacklist.IsBanned(
                            userId,
                            out DateTime _,
                            out string _
                        )
                    )
                    {
                        GameManager.Instance.adminTools.Blacklist.RemoveBan(userId);
                        SendError(requestId, "Game did not persist timed ban");
                        return;
                    }

                    banSuccess = true;
                    banMethod = "AdminTools.Blacklist (timed)";
                }
                else if (playerData != null && Platform.BlockedPlayerList.Instance != null)
                {
                    var listEntry = Platform.BlockedPlayerList.Instance.AddOrUpdatePlayer(
                        playerData.PlayerData,
                        DateTime.UtcNow,
                        true,
                        false
                    );

                    if (listEntry != null)
                    {
                        banSuccess = true;
                        banMethod = "BlockedPlayerList (permanent)";
                    }
                }

                if (!banSuccess)
                {
                    AddBanKeepingStaff(userId, banUntil, banReason);
                    if (
                        !GameManager.Instance.adminTools.Blacklist.IsBanned(
                            userId,
                            out DateTime _,
                            out string _
                        )
                    )
                    {
                        SendError(requestId, "Game did not persist ban");
                        return;
                    }
                    banMethod = "AdminTools.Blacklist";
                }

                // Disconnect only after game-owned moderation state is active.
                if (cInfo != null)
                {
                    var kickData = new GameUtils.KickPlayerData(
                        GameUtils.EKickReason.ManualKick,
                        0,
                        default(DateTime),
                        banReason
                    );
                    GameUtils.KickPlayerForClientInfo(cInfo, kickData);
                }

                StateMirror.Instance.RefreshBans();

                LogService.Instance.Debug(
                    $"Banned player {playerName} ({args.Player.GameId}) using {banMethod}: {banReason}, expires: {(banUntil == DateTime.MaxValue ? "never" : banUntil.ToString("o"))}"
                );

                Send(WebSocketMessage.CreateResponse(requestId, null));
            });
        }

        public static async Task UnbanPlayer(string requestId, TakaroUnbanPlayerArgs args)
        {
            if (args == null || !BanIdentity.IsEosGameId(args.GameId))
            {
                SendError(
                    requestId,
                    "Invalid or missing gameId parameter: expected an EOS id",
                    ProtocolErrorCodes.InvalidArgs
                );
                return;
            }

            await MainThreadDispatcher.Instance.Run(() =>
            {
                PlatformUserIdentifierAbs userId = PlatformUserIdentifierAbs.FromCombinedString(
                    $"EOS_{args.GameId}"
                );
                string playerName = null;
                bool blockedLifted = false;

                if (Platform.BlockedPlayerList.Instance != null)
                {
                    var blockedEntry = Platform.BlockedPlayerList.Instance.GetPlayerStateInfo(
                        userId
                    );

                    if (blockedEntry != null && blockedEntry.Blocked)
                    {
                        var result = blockedEntry.SetBlockState(false);

                        if (result.Item1)
                        {
                            blockedLifted = true;
                            playerName = blockedEntry.PlayerData.PlayerName.Text;
                        }
                    }
                }

                // listBans merges both stores and reports a Steam_/XBL_ entry under the
                // player's EOS id, so lift every Blacklist entry that resolves to
                // args.GameId even when the BlockedPlayerList held one as well.
                var blacklist = GameManager.Instance.adminTools.Blacklist;
                PersistentPlayerList playerList = GameManager.Instance.GetPersistentPlayerList();
                var banned = new List<PlatformUserIdentifierAbs>();
                var resolved = new List<PersistentPlayerData>();
                var entries = new List<KeyValuePair<string, string>>();
                foreach (var ban in blacklist.GetBanned())
                {
                    if (ban.UserIdentifier == null)
                        continue;

                    PersistentPlayerData player = StateMirror.FindPersistentPlayer(
                        playerList,
                        ban.UserIdentifier
                    );
                    banned.Add(ban.UserIdentifier);
                    resolved.Add(player);
                    entries.Add(
                        new KeyValuePair<string, string>(
                            ban.UserIdentifier.CombinedString,
                            player?.PrimaryId?.CombinedString
                        )
                    );
                }

                List<int> toLift = BanIdentity.SelectEntriesToLift(args.GameId, entries);
                foreach (int index in toLift)
                {
                    if (playerName == null && resolved[index] != null)
                        playerName = resolved[index].PlayerName.playerName.Text;
                    blacklist.RemoveBan(banned[index]);
                }

                string unbanMethod = BanIdentity.UnbanMethod(blockedLifted, toLift.Count);
                if (unbanMethod == null)
                {
                    SendError(
                        requestId,
                        "Player not found in ban list or failed to unban",
                        ProtocolErrorCodes.NotFound
                    );
                    return;
                }

                StateMirror.Instance.RefreshBans();

                LogService.Instance.Debug(
                    $"Unbanned player {playerName} ({args.GameId}) using {unbanMethod}"
                );

                Send(WebSocketMessage.CreateResponse(requestId, null));
            });
        }

        public static async Task TeleportPlayer(string requestId, TakaroTeleportPlayerArgs args)
        {
            if (args == null || args.Player == null || string.IsNullOrEmpty(args.Player.GameId))
            {
                SendError(
                    requestId,
                    "Invalid or missing gameId parameter",
                    ProtocolErrorCodes.InvalidArgs
                );
                return;
            }

            await MainThreadDispatcher.Instance.Run(() =>
            {
                ClientInfo cInfo = Shared.GetClientInfoFromGameId(args.Player.GameId);
                if (cInfo == null)
                {
                    SendError(requestId, "Player not found", ProtocolErrorCodes.NotFound);
                    return;
                }

                if (
                    !GameManager.Instance.World.Players.dict.TryGetValue(
                        cInfo.entityId,
                        out EntityPlayer player
                    )
                )
                {
                    SendError(requestId, "Player entity not found", ProtocolErrorCodes.NotFound);
                    return;
                }

                if (!player.IsSpawned())
                {
                    SendError(requestId, "Player is not spawned");
                    return;
                }

                if (player.IsDead())
                {
                    SendError(requestId, "Player is dead");
                    return;
                }

                Vector3 targetPosition = new Vector3(args.X, args.Y, args.Z);
                ClampToWorldBounds(ref targetPosition);

                cInfo.SendPackage(
                    NetPackageManager
                        .GetPackage<NetPackageTeleportPlayer>()
                        .Setup(targetPosition, null, false)
                );

                LogService.Instance.Debug(
                    $"Teleported player {cInfo.playerName} to ({targetPosition.x}, {targetPosition.y}, {targetPosition.z})"
                );

                Send(WebSocketMessage.CreateResponse(requestId, null));
            });
        }

        public static async Task Shutdown(string requestId)
        {
            LogService.Instance.Info("Initiating immediate server shutdown");

            var tcs = new TaskCompletionSource<string>();
            var cr = new CommandResult("shutdown", tcs);
            SdtdConsole.Instance.ExecuteAsync("shutdown", cr);
            await tcs.Task;

            Send(WebSocketMessage.CreateResponse(requestId, null));
        }

        /// <summary>
        /// The game's AddBan also deletes the player's serveradmin.xml user entry, so
        /// a timed ban used to strip an admin or moderator for good. A ban must not
        /// change staff rights: the entry is put back as it was.
        /// </summary>
        private static void AddBanKeepingStaff(
            PlatformUserIdentifierAbs userId,
            DateTime banUntil,
            string banReason
        )
        {
            AdminTools adminTools = GameManager.Instance.adminTools;
            lock (adminTools)
            {
                bool wasStaff = adminTools
                    .Users.GetUsers()
                    .TryGetValue(userId, out AdminUsers.UserPermission staff);
                adminTools.Blacklist.AddBan(BanIdentity.AdminBanLabel, userId, banUntil, banReason);
                if (wasStaff && !adminTools.Users.GetUsers().ContainsKey(userId))
                {
                    adminTools.Users.AddUser(
                        staff.Name,
                        staff.UserIdentifier,
                        staff.PermissionLevel
                    );
                    LogService.Instance.Info(
                        $"Kept the admin entry (permission level {staff.PermissionLevel}) of banned player {userId.CombinedString}"
                    );
                }
            }
        }

        private static void ClampToWorldBounds(ref Vector3 position)
        {
            float x = position.x;
            float z = position.z;
            float positiveX,
                positiveY,
                negativeX,
                negativeY;

            string gameWorld = GamePrefs.GetString(EnumGamePrefs.GameWorld);
            if (gameWorld.ToLower() == "navezgane")
            {
                positiveX = 3000;
                positiveY = 3000;
                negativeX = -3000;
                negativeY = -3000;
            }
            else
            {
                IChunkProvider chunkProvider = GameManager.Instance.World.ChunkCache.ChunkProvider;
                positiveX = chunkProvider.GetWorldSize().x;
                positiveY = chunkProvider.GetWorldSize().y;
                negativeX = chunkProvider.GetWorldSize().x * -1;
                negativeY = chunkProvider.GetWorldSize().y * -1;
            }

            bool outside = false;
            if (x >= positiveX)
            {
                outside = true;
                x = positiveX - 10;
            }
            else if (x <= negativeX)
            {
                outside = true;
                x = negativeX + 10;
            }

            if (z >= positiveY)
            {
                outside = true;
                z = positiveY - 10;
            }
            else if (z <= negativeY)
            {
                outside = true;
                z = negativeY + 10;
            }

            if (outside)
            {
                LogService.Instance.Warn(
                    $"Teleport coordinates ({position.x}, {position.z}) were outside world bounds, adjusted to ({x}, {z})"
                );
                position = new Vector3(x, position.y, z);
            }
        }

        private static void Send(WebSocketMessage message)
        {
            WebSocketTransport.Instance.Send(message);
        }

        private static void SendError(
            string requestId,
            string errorMessage,
            string code = ProtocolErrorCodes.GameError
        )
        {
            WebSocketTransport.Instance.SendErrorResponse(requestId, errorMessage, code);
        }
    }
}
