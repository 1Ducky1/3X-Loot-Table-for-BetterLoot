using Oxide.Core;
using Oxide.Core.Plugins;
using Oxide.Game.Rust.Libraries;
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Newtonsoft.Json;

namespace Oxide.Plugins
{
    [Info("Trade", "Lucky Luciano", "1.0.0")]
    [Description("Advanced trading system with Shopfront UI and permissions")]
    
    public class Trade : RustPlugin
    {
        private const string TRADE_PERMISSION = "trade.use";
        private const string TRADE_ADMIN = "trade.admin";
        
        private Dictionary<ulong, TradeSession> activeSessions = new Dictionary<ulong, TradeSession>();
        private Dictionary<ulong, PlayerTradeData> playerTradeData = new Dictionary<ulong, PlayerTradeData>();
        
        private ConfigData config;
        private TradeLogger tradeLogger;

        #region Classes

        public class TradeSession
        {
            public ulong Player1 { get; set; }
            public ulong Player2 { get; set; }
            public Dictionary<int, TradeItem> Player1Items { get; set; } = new Dictionary<int, TradeItem>();
            public Dictionary<int, TradeItem> Player2Items { get; set; } = new Dictionary<int, TradeItem>();
            public bool Player1Accepted { get; set; }
            public bool Player2Accepted { get; set; }
            public float StartTime { get; set; }
            public int TradeSlots { get; set; } = 6;
        }

        public class TradeItem
        {
            public string ShortName { get; set; }
            public int Amount { get; set; }
            public int SkinId { get; set; }
            public string DisplayName { get; set; }
        }

        public class PlayerTradeData
        {
            public ulong PlayerId { get; set; }
            public int TradesCompleted { get; set; }
            public float TotalValueTraded { get; set; }
        }

        public class TradeLogger
        {
            private Plugin plugin;
            
            public TradeLogger(Plugin plugin)
            {
                this.plugin = plugin;
            }

            public void LogTrade(ulong player1, ulong player2, Dictionary<int, TradeItem> items1, Dictionary<int, TradeItem> items2)
            {
                if (!config.EnableTradeLogs)
                    return;

                string logEntry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Trade completed between {player1} and {player2}\n";
                logEntry += $"Player 1 ({player1}) gave: {string.Join(", ", items1.Values.Select(x => $"{x.Amount}x {x.ShortName}"))}\n";
                logEntry += $"Player 2 ({player2}) gave: {string.Join(", ", items2.Values.Select(x => $"{x.Amount}x {x.ShortName}"))}\n";
                
                plugin.LogToFile("trade_logs", logEntry, plugin);
            }
        }

        #endregion

        #region Configuration

        public class ConfigData
        {
            [JsonProperty("EnableTradeLogs")]
            public bool EnableTradeLogs { get; set; } = true;

            [JsonProperty("DisableTradeInBuildingBlocked")]
            public bool DisableTradeInBuildingBlocked { get; set; } = true;

            [JsonProperty("DisableTradeWhenWounded")]
            public bool DisableTradeWhenWounded { get; set; } = true;

            [JsonProperty("DisableTradeInAirWater")]
            public bool DisableTradeInAirWater { get; set; } = true;

            [JsonProperty("DisableTradeWhenMounted")]
            public bool DisableTradeWhenMounted { get; set; } = true;

            [JsonProperty("MaxWalkDistance")]
            public float MaxWalkDistance { get; set; } = 5f;

            [JsonProperty("TradeTimeout")]
            public float TradeTimeout { get; set; } = 60f;

            [JsonProperty("ChatIconId")]
            public ulong ChatIconId { get; set; } = 0;

            [JsonProperty("PermissionSettings")]
            public Dictionary<string, PermissionConfig> PermissionSettings { get; set; } = new Dictionary<string, PermissionConfig>
            {
                {
                    "default",
                    new PermissionConfig
                    {
                        TradeSlots = 6,
                        MaxDistance = 10f,
                        Blacklist = new List<string>()
                    }
                }
            };

            [JsonProperty("SupportNoEscape")]
            public bool SupportNoEscape { get; set; } = true;

            [JsonProperty("SupportIgnorePlugin")]
            public bool SupportIgnorePlugin { get; set; } = true;
        }

        public class PermissionConfig
        {
            [JsonProperty("TradeSlots")]
            public int TradeSlots { get; set; } = 6;

            [JsonProperty("MaxDistance")]
            public float MaxDistance { get; set; } = 10f;

            [JsonProperty("Blacklist")]
            public List<string> Blacklist { get; set; } = new List<string>();
        }

        protected override void LoadConfig()
        {
            base.LoadConfig();
            try
            {
                config = Config.ReadObject<ConfigData>();
                if (config == null) throw new Exception();
                SaveConfig();
            }
            catch
            {
                Puts("Error reading config, creating new config...");
                LoadDefaultConfig();
            }
        }

        protected override void LoadDefaultConfig()
        {
            config = new ConfigData();
            SaveConfig();
        }

        protected override void SaveConfig() => Config.WriteObject(config);

        #endregion

        #region Initialization

        private void Init()
        {
            LoadConfig();
            tradeLogger = new TradeLogger(this);
            
            // Register permissions
            permission.RegisterPermission(TRADE_PERMISSION, this);
            permission.RegisterPermission(TRADE_ADMIN, this);
            
            // Register permission groups
            foreach (var perm in config.PermissionSettings.Keys)
            {
                permission.RegisterPermission($"trade.{perm}", this);
            }
        }

        private void OnServerInitialized()
        {
            // Cleanup old sessions periodically
            InvokeRepeating("CleanupExpiredSessions", 30f, 30f);
        }

        #endregion

        #region Commands

        [ChatCommand("trade")]
        private void CmdTrade(BasePlayer player, string command, string[] args)
        {
            if (!permission.UserHasPermission(player.UserIDString, TRADE_PERMISSION))
            {
                SendReply(player, "You don't have permission to use trading.");
                return;
            }

            if (args.Length == 0)
            {
                SendReply(player, "Usage: /trade <player_name> - Start trading with a player");
                return;
            }

            string targetName = string.Join(" ", args);
            BasePlayer target = FindPlayer(targetName);

            if (target == null)
            {
                SendReply(player, "Player not found.");
                return;
            }

            if (target == player)
            {
                SendReply(player, "You can't trade with yourself.");
                return;
            }

            if (!CanTrade(player, target, out string reason))
            {
                SendReply(player, $"Cannot start trade: {reason}");
                return;
            }

            StartTradeSession(player, target);
        }

        [ConsoleCommand("trade.accept")]
        private void CmdTradeAccept(ConsoleSystem.Arg arg)
        {
            if (arg.Player() == null) return;
            
            BasePlayer player = arg.Player();
            if (!activeSessions.TryGetValue(player.userID, out TradeSession session))
            {
                SendReply(player, "No active trade session.");
                return;
            }

            AcceptTrade(player, session);
        }

        [ConsoleCommand("trade.decline")]
        private void CmdTradeDecline(ConsoleSystem.Arg arg)
        {
            if (arg.Player() == null) return;
            
            BasePlayer player = arg.Player();
            CancelTradeSession(player.userID);
            SendReply(player, "Trade declined.");
        }

        #endregion

        #region Trade Logic

        private void StartTradeSession(BasePlayer player1, BasePlayer player2)
        {
            if (activeSessions.ContainsKey(player1.userID) || activeSessions.ContainsKey(player2.userID))
            {
                SendReply(player1, "One of you is already in a trade.");
                return;
            }

            TradeSession session = new TradeSession
            {
                Player1 = player1.userID,
                Player2 = player2.userID,
                StartTime = Time.realtimeSinceStartup,
                TradeSlots = GetTradeSlots(player1)
            };

            activeSessions[player1.userID] = session;
            activeSessions[player2.userID] = session;

            SendReply(player1, $"Trade started with {player2.displayName}. Use /trade accept to confirm.");
            SendReply(player2, $"{player1.displayName} wants to trade with you. Use /trade accept to confirm.");

            ShowTradeUI(player1, session);
            ShowTradeUI(player2, session);
        }

        private void ShowTradeUI(BasePlayer player, TradeSession session)
        {
            // This would integrate with your UI system
            // For now, we'll send a message
            SendReply(player, "Trade UI would be displayed here.");
        }

        private void AcceptTrade(BasePlayer player, TradeSession session)
        {
            if (player.userID == session.Player1)
            {
                session.Player1Accepted = true;
            }
            else
            {
                session.Player2Accepted = true;
            }

            if (session.Player1Accepted && session.Player2Accepted)
            {
                CompleteTrade(session);
            }
        }

        private void CompleteTrade(TradeSession session)
        {
            BasePlayer player1 = BasePlayer.FindByID(session.Player1);
            BasePlayer player2 = BasePlayer.FindByID(session.Player2);

            if (player1 == null || player2 == null)
            {
                CancelTradeSession(session.Player1);
                CancelTradeSession(session.Player2);
                return;
            }

            // Move items
            foreach (var item in session.Player1Items.Values)
            {
                GiveItem(player2, item);
            }

            foreach (var item in session.Player2Items.Values)
            {
                GiveItem(player1, item);
            }

            // Log trade
            tradeLogger.LogTrade(session.Player1, session.Player2, session.Player1Items, session.Player2Items);

            SendReply(player1, "Trade completed successfully!");
            SendReply(player2, "Trade completed successfully!");

            CancelTradeSession(session.Player1);
            CancelTradeSession(session.Player2);
        }

        private void GiveItem(BasePlayer player, TradeItem tradeItem)
        {
            ItemDefinition itemDef = ItemManager.FindItemDefinition(tradeItem.ShortName);
            if (itemDef == null) return;

            Item item = ItemManager.Create(itemDef, tradeItem.Amount, tradeItem.SkinId);
            if (item != null)
            {
                player.GiveItem(item);
            }
        }

        private void CancelTradeSession(ulong playerId)
        {
            if (activeSessions.TryGetValue(playerId, out TradeSession session))
            {
                activeSessions.Remove(session.Player1);
                activeSessions.Remove(session.Player2);
            }
        }

        private void CleanupExpiredSessions()
        {
            float currentTime = Time.realtimeSinceStartup;
            List<ulong> expiredSessions = new List<ulong>();

            foreach (var kvp in activeSessions)
            {
                if (currentTime - kvp.Value.StartTime > config.TradeTimeout)
                {
                    expiredSessions.Add(kvp.Key);
                }
            }

            foreach (var playerId in expiredSessions)
            {
                CancelTradeSession(playerId);
                BasePlayer player = BasePlayer.FindByID(playerId);
                if (player != null)
                {
                    SendReply(player, "Trade session expired.");
                }
            }
        }

        #endregion

        #region Validation

        private bool CanTrade(BasePlayer player1, BasePlayer player2, out string reason)
        {
            reason = "";

            // Check building blocked
            if (config.DisableTradeInBuildingBlocked)
            {
                if (player1.IsBuildingBlocked() || player2.IsBuildingBlocked())
                {
                    reason = "Cannot trade in building blocked zones.";
                    return false;
                }
            }

            // Check wounded
            if (config.DisableTradeWhenWounded)
            {
                if (player1.IsWounded() || player2.IsWounded())
                {
                    reason = "Cannot trade while wounded.";
                    return false;
                }
            }

            // Check in air/water
            if (config.DisableTradeInAirWater)
            {
                if (player1.IsSwimming() || player2.IsSwimming() || !IsPlayerGrounded(player1) || !IsPlayerGrounded(player2))
                {
                    reason = "Cannot trade while in air or water.";
                    return false;
                }
            }

            // Check mounted
            if (config.DisableTradeWhenMounted)
            {
                if (player1.GetMounted() != null || player2.GetMounted() != null)
                {
                    reason = "Cannot trade while mounted.";
                    return false;
                }
            }

            // Check distance
            float distance = Vector3.Distance(player1.transform.position, player2.transform.position);
            float maxDistance = GetMaxDistance(player1);
            if (distance > maxDistance)
            {
                reason = $"Players too far apart. Max distance: {maxDistance}m";
                return false;
            }

            // Check NoEscape support
            if (config.SupportNoEscape && IsPlayerInNoEscapeZone(player1, player2))
            {
                reason = "Cannot trade in protected zones.";
                return false;
            }

            return true;
        }

        private bool IsPlayerGrounded(BasePlayer player)
        {
            return player.GetComponent<Rigidbody>() != null && Physics.Raycast(player.transform.position, Vector3.down, 0.1f);
        }

        private bool IsPlayerInNoEscapeZone(BasePlayer player1, BasePlayer player2)
        {
            // Check if NoEscape plugin is loaded and if players are in safe zones
            // This would require checking with the NoEscape plugin
            return false;
        }

        private int GetTradeSlots(BasePlayer player)
        {
            foreach (var perm in config.PermissionSettings.Keys)
            {
                if (permission.UserHasPermission(player.UserIDString, $"trade.{perm}"))
                {
                    return config.PermissionSettings[perm].TradeSlots;
                }
            }

            return config.PermissionSettings["default"].TradeSlots;
        }

        private float GetMaxDistance(BasePlayer player)
        {
            foreach (var perm in config.PermissionSettings.Keys)
            {
                if (permission.UserHasPermission(player.UserIDString, $"trade.{perm}"))
                {
                    return config.PermissionSettings[perm].MaxDistance;
                }
            }

            return config.PermissionSettings["default"].MaxDistance;
        }

        #endregion

        #region Utilities

        private BasePlayer FindPlayer(string nameOrId)
        {
            if (ulong.TryParse(nameOrId, out ulong id))
            {
                return BasePlayer.FindByID(id);
            }

            return BasePlayer.FindByName(nameOrId);
        }

        #endregion

        #region Hooks

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            CancelTradeSession(player.userID);
        }

        private void OnPlayerWound(HitInfo info)
        {
            if (info?.HitEntity is BasePlayer player && activeSessions.ContainsKey(player.userID))
            {
                CancelTradeSession(player.userID);
                SendReply(player, "Trade cancelled - you were wounded.");
            }
        }

        #endregion

        #region Localization

        protected override void LoadDefaultMessages()
        {
            lang.RegisterMessages(new Dictionary<string, string>
            {
                ["NoPermission"] = "You don't have permission to use this command.",
                ["TradeStarted"] = "Trade started with {0}",
                ["TradeCompleted"] = "Trade completed successfully!",
                ["TradeCancelled"] = "Trade cancelled.",
                ["PlayerNotFound"] = "Player not found.",
                ["TradeInProgress"] = "One of you is already in a trade.",
                ["CannotTradeWithSelf"] = "You can't trade with yourself.",
                ["BuildingBlocked"] = "Cannot trade in building blocked zones.",
                ["Wounded"] = "Cannot trade while wounded.",
                ["InAirWater"] = "Cannot trade while in air or water.",
                ["Mounted"] = "Cannot trade while mounted.",
                ["TooFar"] = "Players are too far apart.",
            }, this);
        }

        #endregion
    }
}
