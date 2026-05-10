using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vintagestory.API.Datastructures;
using System.Threading;
using System.Threading.Tasks;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace OpenServerQuery;

public sealed class OpenServerQueryModSystem : ModSystem
{
    private const string ConfigFileName = "openserverquery.json";
    private const string ModName = "OpenServerQuery";
    private const string DefaultIngressPath = "/api/osq/report";
    private const int RealtimePushThrottleMs = 800;

    private static readonly Regex TokenRegex = new Regex("^[A-Za-z0-9_-]{16,256}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex HostRegex = new Regex("^[A-Za-z0-9.-]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private static readonly HttpClient SharedHttpClient = CreateHttpClient();

    private readonly object configLock = new object();
    private readonly object stateLock = new object();
    private readonly object activityLock = new object();
    private readonly Dictionary<string, EndpointRuntimeState> endpointState = new Dictionary<string, EndpointRuntimeState>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HostValidationCacheEntry> hostValidationCache = new Dictionary<string, HostValidationCacheEntry>(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<ChatMessageEntry> recentChatMessages = new Queue<ChatMessageEntry>();
    private readonly Queue<PlayerEventEntry> recentPlayerEvents = new Queue<PlayerEventEntry>();

    private ICoreServerAPI? sapi;
    private OpenServerQueryConfig config = new OpenServerQueryConfig();

    private long pushListenerId = -1;
    private int pushInProgress;
    private long lastRealtimePushUnixMs;
    private CancellationTokenSource? lifetimeCts;

    public override bool ShouldLoad(EnumAppSide forSide)
    {
        return forSide == EnumAppSide.Server;
    }

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        lifetimeCts = new CancellationTokenSource();

        LoadConfigFromDisk(persistIfSanitized: true);
        RegisterServerEventHooks();
        RegisterCommands();
        RebindPushListener();

        LogNotification("{0} initialized. Endpoints: {1}", ModName, SafeEndpointCount());
    }

    public override void Dispose()
    {
        try
        {
            UnregisterServerEventHooks();
        }
        catch
        {
        }

        try
        {
            if (sapi != null && pushListenerId != -1)
            {
                sapi.Event.UnregisterGameTickListener(pushListenerId);
                pushListenerId = -1;
            }
        }
        catch
        {
        }

        try
        {
            lifetimeCts?.Cancel();
            lifetimeCts?.Dispose();
            lifetimeCts = null;
        }
        catch
        {
        }
    }

    private void RegisterServerEventHooks()
    {
        if (sapi == null)
        {
            return;
        }

        sapi.Event.PlayerChat += OnPlayerChat;
        sapi.Event.PlayerJoin += OnPlayerJoin;
        sapi.Event.PlayerNowPlaying += OnPlayerNowPlaying;
        sapi.Event.PlayerLeave += OnPlayerLeave;
        sapi.Event.PlayerDisconnect += OnPlayerDisconnect;
    }

    private void UnregisterServerEventHooks()
    {
        if (sapi == null)
        {
            return;
        }

        sapi.Event.PlayerChat -= OnPlayerChat;
        sapi.Event.PlayerJoin -= OnPlayerJoin;
        sapi.Event.PlayerNowPlaying -= OnPlayerNowPlaying;
        sapi.Event.PlayerLeave -= OnPlayerLeave;
        sapi.Event.PlayerDisconnect -= OnPlayerDisconnect;
    }

    private void OnPlayerChat(IServerPlayer byPlayer, int channelId, ref string message, ref string data, BoolRef consumed)
    {
        OpenServerQueryConfig snapshot;
        lock (configLock)
        {
            snapshot = CloneConfig(config);
        }

        if (!snapshot.IncludeChatMessages)
        {
            return;
        }

        string sender = byPlayer.PlayerName ?? string.Empty;
        string senderUid = byPlayer.PlayerUID ?? string.Empty;
        string chat = TrimForLog(message ?? string.Empty, snapshot.MaxChatMessageLength);
        string chatData = TrimForLog(data ?? string.Empty, snapshot.MaxChatMessageLength);

        ChatMessageEntry entry = new ChatMessageEntry
        {
            TimestampUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ChannelId = channelId,
            SenderName = sender,
            SenderUid = senderUid,
            Message = chat,
            Data = chatData
        };

        lock (activityLock)
        {
            recentChatMessages.Enqueue(entry);
            while (recentChatMessages.Count > snapshot.MaxRecentChatMessages)
            {
                recentChatMessages.Dequeue();
            }
        }

        TryTriggerRealtimePush();
    }

    private void OnPlayerJoin(IServerPlayer byPlayer)
    {
        EnqueuePlayerEvent(byPlayer, "Join");
    }

    private void OnPlayerNowPlaying(IServerPlayer byPlayer)
    {
        EnqueuePlayerEvent(byPlayer, "NowPlaying");
    }

    private void OnPlayerLeave(IServerPlayer byPlayer)
    {
        EnqueuePlayerEvent(byPlayer, "Leave");
    }

    private void OnPlayerDisconnect(IServerPlayer byPlayer)
    {
        EnqueuePlayerEvent(byPlayer, "Disconnect");
    }

    private void EnqueuePlayerEvent(IServerPlayer byPlayer, string eventType)
    {
        OpenServerQueryConfig snapshot;
        lock (configLock)
        {
            snapshot = CloneConfig(config);
        }

        if (!snapshot.IncludePlayerEvents)
        {
            return;
        }

        PlayerEventEntry entry = new PlayerEventEntry
        {
            TimestampUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            EventType = eventType,
            PlayerName = byPlayer.PlayerName ?? string.Empty,
            PlayerUid = byPlayer.PlayerUID ?? string.Empty,
            ConnectionState = byPlayer.ConnectionState.ToString()
        };

        lock (activityLock)
        {
            recentPlayerEvents.Enqueue(entry);
            while (recentPlayerEvents.Count > snapshot.MaxRecentPlayerEvents)
            {
                recentPlayerEvents.Dequeue();
            }
        }

        TryTriggerRealtimePush();
    }

    private void RegisterCommands()
    {
        if (sapi == null)
        {
            return;
        }

        CommandArgumentParsers parsers = sapi.ChatCommands.Parsers;

        sapi.ChatCommands.Create("osq")
            .WithDescription("OpenServerQuery management commands")
            .RequiresPrivilege(Privilege.controlserver)
            .BeginSubCommand("add")
                .WithDescription("Add or update one token endpoint. Usage: /osq add <Token> [Domain]")
                .WithArgs(parsers.Word("token"), parsers.OptionalAll("domain"))
                .HandleWith(CmdAdd)
            .EndSubCommand()
            .BeginSubCommand("remove")
                .WithDescription("Remove endpoint(s). Usage: /osq remove [Domain|all]. Empty means remove all.")
                .WithArgs(parsers.OptionalAll("domain_or_all"))
                .HandleWith(CmdRemove)
            .EndSubCommand()
            .BeginSubCommand("list")
                .WithDescription("List configured endpoints (tokens are masked)")
                .HandleWith(CmdList)
            .EndSubCommand()
            .BeginSubCommand("reloadconfig")
                .WithDescription("Reload openserverquery.json from disk")
                .HandleWith(CmdReloadConfig)
            .EndSubCommand();
    }

    private TextCommandResult CmdAdd(TextCommandCallingArgs args)
    {
        string token = ((string?)args[0] ?? string.Empty).Trim();
        string domainInput = ((string?)args[1] ?? string.Empty).Trim();

        if (!TryValidateToken(token, out string tokenError))
        {
            return TextCommandResult.Error(tokenError);
        }

        OpenServerQueryConfig snapshot;
        lock (configLock)
        {
            snapshot = CloneConfig(config);
        }

        if (domainInput.Length == 0)
        {
            domainInput = snapshot.DefaultDomain?.Trim() ?? string.Empty;
            if (domainInput.Length == 0)
            {
                return TextCommandResult.Error("Domain is missing. Provide [Domain] or configure DefaultDomain in openserverquery.json.");
            }
        }

        if (string.Equals(domainInput, "VSSL", StringComparison.OrdinalIgnoreCase))
        {
            domainInput = "http://127.0.0.1:18089/api/osq/report";
        }

        if (!TryNormalizeEndpointUrl(domainInput, snapshot, out string normalizedUrl, out string urlError))
        {
            return TextCommandResult.Error(urlError);
        }

        int newCount;
        lock (configLock)
        {
            OpenServerQueryEndpoint? endpoint = config.Endpoints.FirstOrDefault(e => string.Equals(e.Domain, normalizedUrl, StringComparison.OrdinalIgnoreCase));
            if (endpoint == null)
            {
                if (config.Endpoints.Count >= config.MaxEndpoints)
                {
                    return TextCommandResult.Error($"Endpoint limit reached ({config.MaxEndpoints}).");
                }

                endpoint = new OpenServerQueryEndpoint
                {
                    Domain = normalizedUrl,
                    Token = token,
                    Enabled = true
                };
                config.Endpoints.Add(endpoint);
            }
            else
            {
                endpoint.Token = token;
                endpoint.Enabled = true;
            }

            newCount = config.Endpoints.Count;
            SaveConfigUnsafe();
        }

        return TextCommandResult.Success($"Endpoint added/updated: {normalizedUrl}. Total endpoints: {newCount}.");
    }

    private TextCommandResult CmdRemove(TextCommandCallingArgs args)
    {
        string raw = ((string?)args[0] ?? string.Empty).Trim();

        lock (configLock)
        {
            if (raw.Length == 0 || raw.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                int removedAll = config.Endpoints.Count;
                config.Endpoints.Clear();
                SaveConfigUnsafe();
                lock (stateLock)
                {
                    endpointState.Clear();
                }
                return TextCommandResult.Success($"Removed {removedAll} endpoint(s).");
            }

            if (!TryNormalizeEndpointUrl(raw, config, out string normalizedUrl, out string urlError))
            {
                return TextCommandResult.Error(urlError);
            }

            int removed = config.Endpoints.RemoveAll(e => string.Equals(e.Domain, normalizedUrl, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                return TextCommandResult.Error($"Endpoint not found: {normalizedUrl}");
            }

            SaveConfigUnsafe();
            lock (stateLock)
            {
                endpointState.Remove(normalizedUrl);
            }

            return TextCommandResult.Success($"Removed {removed} endpoint(s): {normalizedUrl}");
        }
    }

    private TextCommandResult CmdList(TextCommandCallingArgs args)
    {
        OpenServerQueryConfig snapshot;
        lock (configLock)
        {
            snapshot = CloneConfig(config);
        }

        if (snapshot.Endpoints.Count == 0)
        {
            return TextCommandResult.Success("No endpoints configured.");
        }

        StringBuilder sb = new StringBuilder();
        sb.AppendLine($"Enabled: {snapshot.Enabled}");
        sb.AppendLine($"PushIntervalSeconds: {snapshot.PushIntervalSeconds}");
        sb.AppendLine($"RequestTimeoutSeconds: {snapshot.RequestTimeoutSeconds}");
        sb.AppendLine($"RequireHttps: {snapshot.RequireHttps}");
        sb.AppendLine($"RejectPrivateAddressTargets: {snapshot.RejectPrivateAddressTargets}");
        sb.AppendLine($"DefaultDomain: {(string.IsNullOrWhiteSpace(snapshot.DefaultDomain) ? "<empty>" : snapshot.DefaultDomain)}");
        sb.AppendLine($"DefaultPath: {snapshot.DefaultPath}");
        sb.AppendLine($"IncludePlayers: {snapshot.IncludePlayers}");
        sb.AppendLine($"IncludeOfflinePlayers: {snapshot.IncludeOfflinePlayers}");
        sb.AppendLine($"MaxPlayersInPayload: {snapshot.MaxPlayersInPayload}");
        sb.AppendLine($"IncludeChatMessages: {snapshot.IncludeChatMessages}");
        sb.AppendLine($"MaxRecentChatMessages: {snapshot.MaxRecentChatMessages}");
        sb.AppendLine($"MaxChatMessageLength: {snapshot.MaxChatMessageLength}");
        sb.AppendLine($"IncludePlayerEvents: {snapshot.IncludePlayerEvents}");
        sb.AppendLine($"MaxRecentPlayerEvents: {snapshot.MaxRecentPlayerEvents}");
        sb.AppendLine("Endpoints:");

        lock (stateLock)
        {
            for (int i = 0; i < snapshot.Endpoints.Count; i++)
            {
                OpenServerQueryEndpoint ep = snapshot.Endpoints[i];
                endpointState.TryGetValue(ep.Domain, out EndpointRuntimeState? st);

                string statePart = st == null
                    ? "state=never-sent"
                    : $"state={(st.ConsecutiveFailures == 0 ? "ok" : "fail")}, lastAttempt={Fmt(st.LastAttemptUtc)}, lastSuccess={Fmt(st.LastSuccessUtc)}, failCount={st.ConsecutiveFailures}, lastError={(string.IsNullOrWhiteSpace(st.LastError) ? "<none>" : st.LastError)}";

                sb.AppendLine($"{i + 1}. domain={ep.Domain}, enabled={ep.Enabled}, token={MaskToken(ep.Token)}, {statePart}");
            }
        }

        return TextCommandResult.Success(sb.ToString());
    }

    private TextCommandResult CmdReloadConfig(TextCommandCallingArgs args)
    {
        LoadConfigFromDisk(persistIfSanitized: true);
        RebindPushListener();

        return TextCommandResult.Success($"{ConfigFileName} reloaded. Endpoints: {SafeEndpointCount()}.");
    }

    private void LoadConfigFromDisk(bool persistIfSanitized)
    {
        if (sapi == null)
        {
            return;
        }

        OpenServerQueryConfig? loaded;
        try
        {
            loaded = sapi.LoadModConfig<OpenServerQueryConfig>(ConfigFileName);
        }
        catch (Exception ex)
        {
            LogError("{0}: Failed loading {1}. Falling back to defaults. {2}", ModName, ConfigFileName, ex.Message);
            loaded = null;
        }

        if (loaded == null)
        {
            loaded = new OpenServerQueryConfig();
        }

        OpenServerQueryConfig sanitized = SanitizeConfig(loaded, out List<string> warnings, out bool changed);

        lock (configLock)
        {
            config = sanitized;
            if (persistIfSanitized && changed)
            {
                SaveConfigUnsafe();
            }
        }

        if (warnings.Count > 0)
        {
            foreach (string warning in warnings)
            {
                LogWarning("{0}: {1}", ModName, warning);
            }
        }
    }

    private void SaveConfigUnsafe()
    {
        if (sapi == null)
        {
            return;
        }

        try
        {
            sapi.StoreModConfig(config, ConfigFileName);
        }
        catch (Exception ex)
        {
            LogError("{0}: Failed saving {1}. {2}", ModName, ConfigFileName, ex.Message);
        }
    }

    private void RebindPushListener()
    {
        if (sapi == null)
        {
            return;
        }

        if (pushListenerId != -1)
        {
            sapi.Event.UnregisterGameTickListener(pushListenerId);
            pushListenerId = -1;
        }

        OpenServerQueryConfig snapshot;
        lock (configLock)
        {
            snapshot = CloneConfig(config);
        }

        if (!snapshot.Enabled)
        {
            LogNotification("{0}: disabled via config.", ModName);
            return;
        }

        int intervalMs = Math.Max(1, snapshot.PushIntervalSeconds) * 1000;
        pushListenerId = sapi.Event.RegisterGameTickListener(OnPushTick, intervalMs, 5000);
    }

    private void OnPushTick(float dt)
    {
        TryStartPushTask();
    }

    private void TryTriggerRealtimePush()
    {
        if (sapi == null || lifetimeCts == null)
        {
            return;
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long last = Interlocked.Read(ref lastRealtimePushUnixMs);
        if (now - last < RealtimePushThrottleMs)
        {
            return;
        }

        Interlocked.Exchange(ref lastRealtimePushUnixMs, now);
        TryStartPushTask();
    }

    private void TryStartPushTask()
    {
        if (sapi == null || lifetimeCts == null)
        {
            return;
        }

        if (Interlocked.Exchange(ref pushInProgress, 1) == 1)
        {
            return;
        }

        CancellationToken token = lifetimeCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await PushServerSnapshotAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                LogWarning("{0}: unhandled push task exception: {1}", ModName, ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref pushInProgress, 0);
            }
        }, token);
    }

    private async Task PushServerSnapshotAsync(CancellationToken token)
    {
        if (sapi == null)
        {
            return;
        }

        OpenServerQueryConfig snapshot;
        lock (configLock)
        {
            snapshot = CloneConfig(config);
        }

        if (!snapshot.Enabled || snapshot.Endpoints.Count == 0)
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string nonce = GenerateNonce();

        ServerSnapshot payload = BuildServerSnapshot(now, nonce, snapshot);
        string json = JsonSerializer.Serialize(payload, JsonOptions);

        foreach (OpenServerQueryEndpoint endpoint in snapshot.Endpoints)
        {
            if (!endpoint.Enabled)
            {
                continue;
            }

            if (!TryValidateToken(endpoint.Token, out string tokenErr))
            {
                SetEndpointFailure(endpoint.Domain, "invalid token in config");
                LogWarning("{0}: endpoint skipped ({1}) - {2}", ModName, endpoint.Domain, tokenErr);
                continue;
            }

            if (!Uri.TryCreate(endpoint.Domain, UriKind.Absolute, out Uri? uri))
            {
                SetEndpointFailure(endpoint.Domain, "invalid normalized endpoint URL");
                continue;
            }

            if (!await IsTargetAllowedAsync(uri, snapshot, token).ConfigureAwait(false))
            {
                SetEndpointFailure(endpoint.Domain, "target blocked by address policy");
                continue;
            }

            await SendEndpointAsync(uri, endpoint.Token, json, now, nonce, snapshot.RequestTimeoutSeconds, token).ConfigureAwait(false);
        }
    }

    private ServerSnapshot BuildServerSnapshot(DateTimeOffset now, string nonce, OpenServerQueryConfig cfgSnapshot)
    {
        if (sapi == null)
        {
            throw new InvalidOperationException("Server API is not initialized");
        }

        IServerConfig cfg = sapi.Server.Config;
        IPlayer[] online = sapi.World.AllOnlinePlayers;

        int playingCount = 0;
        int onlineCount = 0;
        for (int i = 0; i < online.Length; i++)
        {
            if (online[i] is IServerPlayer sp)
            {
                onlineCount++;
                if (sp.ConnectionState == EnumClientState.Playing)
                {
                    playingCount++;
                }
            }
        }

        bool whitelistEnforced = cfg.WhitelistMode == EnumWhitelistMode.On || (cfg.WhitelistMode == EnumWhitelistMode.Default && sapi.Server.IsDedicated);

        string serverDescription = ReadOptionalServerDescription(cfg);

        List<PlayerSnapshotEntry> players = BuildPlayersSnapshot(cfgSnapshot, now);
        List<PlayerEventEntry> playerEvents = new List<PlayerEventEntry>();
        List<ChatMessageEntry> chats = new List<ChatMessageEntry>();

        lock (activityLock)
        {
            if (cfgSnapshot.IncludePlayerEvents && cfgSnapshot.MaxRecentPlayerEvents > 0)
            {
                playerEvents = recentPlayerEvents
                    .TakeLast(cfgSnapshot.MaxRecentPlayerEvents)
                    .Select(ClonePlayerEvent)
                    .ToList();
            }

            if (cfgSnapshot.IncludeChatMessages && cfgSnapshot.MaxRecentChatMessages > 0)
            {
                chats = recentChatMessages
                    .TakeLast(cfgSnapshot.MaxRecentChatMessages)
                    .Select(CloneChatMessage)
                    .ToList();
            }
        }

        string resolvedVersion = ResolveServerVersion();

        return new ServerSnapshot
        {
            ModId = "openserverquery",
            TimestampUtc = now.ToString("O", CultureInfo.InvariantCulture),
            UnixTime = now.ToUnixTimeSeconds(),
            Nonce = nonce,
            Server = new ServerSnapshotBody
            {
                Name = cfg.ServerName ?? string.Empty,
                Version = resolvedVersion,
                NetworkVersion = GameVersion.NetworkVersion,
                ApiVersion = GameVersion.APIVersion,
                Status = sapi.Server.IsShuttingDown ? "ShuttingDown" : sapi.Server.CurrentRunPhase.ToString(),
                WhitelistMode = cfg.WhitelistMode.ToString(),
                WhitelistEnforced = whitelistEnforced,
                HasPassword = !string.IsNullOrWhiteSpace(cfg.Password),
                PlayerCount = playingCount,
                OnlinePlayerCount = onlineCount,
                MaxPlayers = cfg.MaxClients,
                Description = serverDescription,
                WelcomeMessage = cfg.WelcomeMessage ?? string.Empty,
                Dedicated = sapi.Server.IsDedicated,
                ServerIp = sapi.Server.ServerIp ?? string.Empty,
                ServerPort = cfg.Port,
                WorldName = sapi.World.WorldName ?? string.Empty,
                UptimeSeconds = sapi.Server.ServerUptimeSeconds
            },
            Players = players,
            PlayerEvents = playerEvents,
            RecentChats = chats
        };
    }

    private string ResolveServerVersion()
    {
        if (sapi?.WorldManager?.SaveGame != null)
        {
            string lastSaved = sapi.WorldManager.SaveGame.LastSavedGameVersion ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(lastSaved))
            {
                return lastSaved;
            }

            string created = sapi.WorldManager.SaveGame.CreatedGameVersion ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(created))
            {
                return created;
            }
        }

        return GameVersion.ShortGameVersion;
    }

    private List<PlayerSnapshotEntry> BuildPlayersSnapshot(OpenServerQueryConfig cfgSnapshot, DateTimeOffset now)
    {
        if (sapi == null || !cfgSnapshot.IncludePlayers)
        {
            return new List<PlayerSnapshotEntry>();
        }

        Dictionary<string, PlayerSnapshotEntry> dedupe = new Dictionary<string, PlayerSnapshotEntry>(StringComparer.OrdinalIgnoreCase);
        IPlayer[] source = cfgSnapshot.IncludeOfflinePlayers ? sapi.World.AllPlayers : sapi.World.AllOnlinePlayers;

        for (int i = 0; i < source.Length; i++)
        {
            if (source[i] is not IServerPlayer sp)
            {
                continue;
            }

            string uid = sp.PlayerUID ?? string.Empty;
            string key = uid.Length > 0 ? uid : (sp.PlayerName ?? string.Empty);
            if (key.Length == 0 || dedupe.ContainsKey(key))
            {
                continue;
            }

            bool isOnline = sp.ConnectionState != EnumClientState.Offline;
            bool isPlaying = sp.ConnectionState == EnumClientState.Playing;
            float rawPingSeconds = sp.Ping;
            int? pingMs = null;
            if (!float.IsNaN(rawPingSeconds) && !float.IsInfinity(rawPingSeconds) && rawPingSeconds >= 0)
            {
                pingMs = (int)Math.Round(rawPingSeconds * 1000f);
            }

            string delayLevel = GetDelayLevel(pingMs);

            PlayerSnapshotEntry entry = new PlayerSnapshotEntry
            {
                PlayerUid = uid,
                PlayerName = sp.PlayerName ?? string.Empty,
                ClientId = sp.ClientId,
                IsOnline = isOnline,
                IsPlaying = isPlaying,
                ConnectionState = sp.ConnectionState.ToString(),
                PingMs = pingMs,
                DelayLevel = delayLevel,
                Role = sp.Role?.Code ?? string.Empty,
                LastSeenUtc = now.ToString("O", CultureInfo.InvariantCulture)
            };

            dedupe[key] = entry;
        }

        List<PlayerSnapshotEntry> result = dedupe.Values
            .OrderByDescending(p => p.IsOnline)
            .ThenBy(p => p.PlayerName, StringComparer.OrdinalIgnoreCase)
            .Take(cfgSnapshot.MaxPlayersInPayload)
            .ToList();

        return result;
    }

    private static string GetDelayLevel(int? pingMs)
    {
        if (!pingMs.HasValue || pingMs.Value < 0)
        {
            return "unknown";
        }

        if (pingMs.Value < 80)
        {
            return "excellent";
        }

        if (pingMs.Value < 150)
        {
            return "good";
        }

        if (pingMs.Value < 260)
        {
            return "medium";
        }

        if (pingMs.Value < 500)
        {
            return "poor";
        }

        return "bad";
    }

    private static PlayerEventEntry ClonePlayerEvent(PlayerEventEntry src)
    {
        return new PlayerEventEntry
        {
            TimestampUtc = src.TimestampUtc,
            EventType = src.EventType,
            PlayerName = src.PlayerName,
            PlayerUid = src.PlayerUid,
            ConnectionState = src.ConnectionState
        };
    }

    private static ChatMessageEntry CloneChatMessage(ChatMessageEntry src)
    {
        return new ChatMessageEntry
        {
            TimestampUtc = src.TimestampUtc,
            ChannelId = src.ChannelId,
            SenderName = src.SenderName,
            SenderUid = src.SenderUid,
            Message = src.Message,
            Data = src.Data
        };
    }

    private async Task SendEndpointAsync(Uri endpoint, string tokenValue, string payloadJson, DateTimeOffset now, string nonce, int timeoutSeconds, CancellationToken outerToken)
    {
        byte[] bodyBytes = Encoding.UTF8.GetBytes(payloadJson);
        string signature = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(tokenValue), bodyBytes));

        using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenValue);
        req.Headers.TryAddWithoutValidation("X-OSQ-Timestamp", now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        req.Headers.TryAddWithoutValidation("X-OSQ-Nonce", nonce);
        req.Headers.TryAddWithoutValidation("X-OSQ-Signature", signature);
        req.Headers.TryAddWithoutValidation("X-OSQ-Mod", "openserverquery");
        req.Headers.TryAddWithoutValidation("X-OSQ-Version", "1");
        req.Headers.UserAgent.ParseAdd("OpenServerQuery/1.0.0");

        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(3, timeoutSeconds)));

        try
        {
            using HttpResponseMessage response = await SharedHttpClient.SendAsync(req, cts.Token).ConfigureAwait(false);
            if ((int)response.StatusCode >= 200 && (int)response.StatusCode < 300)
            {
                SetEndpointSuccess(endpoint.ToString());
                return;
            }

            string err = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
            SetEndpointFailure(endpoint.ToString(), err);
            MaybeLogEndpointFailure(endpoint.ToString(), err);
        }
        catch (OperationCanceledException) when (!outerToken.IsCancellationRequested)
        {
            string err = "request timeout";
            SetEndpointFailure(endpoint.ToString(), err);
            MaybeLogEndpointFailure(endpoint.ToString(), err);
        }
        catch (Exception ex)
        {
            string err = ex.GetType().Name + ": " + ex.Message;
            SetEndpointFailure(endpoint.ToString(), err);
            MaybeLogEndpointFailure(endpoint.ToString(), err);
        }
    }

    private async Task<bool> IsTargetAllowedAsync(Uri uri, OpenServerQueryConfig snapshot, CancellationToken ct)
    {
        if (IsVsslLoopbackEndpoint(uri))
        {
            return true;
        }

        if (!snapshot.RejectPrivateAddressTargets)
        {
            return true;
        }

        if (IPAddress.TryParse(uri.Host, out IPAddress? ip))
        {
            return IsPublicRoutable(ip);
        }

        string host = uri.Host;
        HostValidationCacheEntry? cached;
        lock (stateLock)
        {
            if (hostValidationCache.TryGetValue(host, out cached) && cached != null && cached.ExpiresAt > DateTimeOffset.UtcNow)
            {
                return cached.Allowed;
            }
        }

        bool allowed = false;
        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            if (addresses.Length > 0)
            {
                allowed = true;
                for (int i = 0; i < addresses.Length; i++)
                {
                    if (!IsPublicRoutable(addresses[i]))
                    {
                        allowed = false;
                        break;
                    }
                }
            }
        }
        catch
        {
            allowed = false;
        }

        lock (stateLock)
        {
            hostValidationCache[host] = new HostValidationCacheEntry
            {
                Allowed = allowed,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            };
        }

        return allowed;
    }

    private static bool IsPublicRoutable(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip))
        {
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();

            if (b[0] == 0 || b[0] == 10 || b[0] == 127)
            {
                return false;
            }

            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
            {
                return false;
            }

            if (b[0] == 169 && b[1] == 254)
            {
                return false;
            }

            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            {
                return false;
            }

            if (b[0] == 192 && b[1] == 0 && b[2] == 0)
            {
                return false;
            }

            if (b[0] == 192 && b[1] == 168)
            {
                return false;
            }

            if (b[0] == 198 && (b[1] == 18 || b[1] == 19))
            {
                return false;
            }

            if (b[0] >= 224)
            {
                return false;
            }

            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal)
            {
                return false;
            }

            if (ip.Equals(IPAddress.IPv6None) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.IPv6Loopback))
            {
                return false;
            }

            byte[] b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC)
            {
                return false;
            }

            return true;
        }

        return false;
    }

    private static bool IsVsslLoopbackEndpoint(Uri uri)
    {
        if (!string.Equals(uri.AbsolutePath.TrimEnd('/'), "/api/osq/report", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (uri.Port != 18089)
        {
            return false;
        }

        if (IPAddress.TryParse(uri.Host, out IPAddress? ip))
        {
            return IPAddress.IsLoopback(ip);
        }

        return string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static HttpClient CreateHttpClient()
    {
        SocketsHttpHandler handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = false,
            MaxConnectionsPerServer = 8,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };

        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private static string GenerateNonce()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static bool TryValidateToken(string token, out string error)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            error = "Token is empty.";
            return false;
        }

        if (!TokenRegex.IsMatch(token))
        {
            error = "Token must be 16-256 chars and match [A-Za-z0-9_-].";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static OpenServerQueryConfig SanitizeConfig(OpenServerQueryConfig input, out List<string> warnings, out bool changed)
    {
        warnings = new List<string>();
        changed = false;

        OpenServerQueryConfig cfg = input ?? new OpenServerQueryConfig();

        int interval = Clamp(cfg.PushIntervalSeconds, 1, 3600);
        if (interval != cfg.PushIntervalSeconds)
        {
            cfg.PushIntervalSeconds = interval;
            warnings.Add("PushIntervalSeconds was out of range and has been clamped to 1-3600.");
            changed = true;
        }

        int timeout = Clamp(cfg.RequestTimeoutSeconds, 3, 60);
        if (timeout != cfg.RequestTimeoutSeconds)
        {
            cfg.RequestTimeoutSeconds = timeout;
            warnings.Add("RequestTimeoutSeconds was out of range and has been clamped to 3-60.");
            changed = true;
        }

        int maxEndpoints = Clamp(cfg.MaxEndpoints, 1, 128);
        if (maxEndpoints != cfg.MaxEndpoints)
        {
            cfg.MaxEndpoints = maxEndpoints;
            warnings.Add("MaxEndpoints was out of range and has been clamped to 1-128.");
            changed = true;
        }

        int maxPlayers = Clamp(cfg.MaxPlayersInPayload, 1, 2048);
        if (maxPlayers != cfg.MaxPlayersInPayload)
        {
            cfg.MaxPlayersInPayload = maxPlayers;
            warnings.Add("MaxPlayersInPayload was out of range and has been clamped to 1-2048.");
            changed = true;
        }

        int maxChatMessages = Clamp(cfg.MaxRecentChatMessages, 0, 1000);
        if (maxChatMessages != cfg.MaxRecentChatMessages)
        {
            cfg.MaxRecentChatMessages = maxChatMessages;
            warnings.Add("MaxRecentChatMessages was out of range and has been clamped to 0-1000.");
            changed = true;
        }

        int maxChatMessageLength = Clamp(cfg.MaxChatMessageLength, 40, 1000);
        if (maxChatMessageLength != cfg.MaxChatMessageLength)
        {
            cfg.MaxChatMessageLength = maxChatMessageLength;
            warnings.Add("MaxChatMessageLength was out of range and has been clamped to 40-1000.");
            changed = true;
        }

        int maxPlayerEvents = Clamp(cfg.MaxRecentPlayerEvents, 0, 1000);
        if (maxPlayerEvents != cfg.MaxRecentPlayerEvents)
        {
            cfg.MaxRecentPlayerEvents = maxPlayerEvents;
            warnings.Add("MaxRecentPlayerEvents was out of range and has been clamped to 0-1000.");
            changed = true;
        }

        string normalizedPath = NormalizePath(cfg.DefaultPath);
        if (!string.Equals(normalizedPath, cfg.DefaultPath, StringComparison.Ordinal))
        {
            cfg.DefaultPath = normalizedPath;
            changed = true;
        }

        string defaultDomain = cfg.DefaultDomain?.Trim() ?? string.Empty;
        if (defaultDomain.Length > 0)
        {
            if (TryNormalizeEndpointUrl(defaultDomain, cfg, out string normalizedDefaultDomain, out string _))
            {
                if (!string.Equals(cfg.DefaultDomain, normalizedDefaultDomain, StringComparison.Ordinal))
                {
                    cfg.DefaultDomain = normalizedDefaultDomain;
                    changed = true;
                }
            }
            else
            {
                cfg.DefaultDomain = string.Empty;
                warnings.Add("DefaultDomain is invalid and was reset to empty.");
                changed = true;
            }
        }

        List<OpenServerQueryEndpoint> sanitizedEndpoints = new List<OpenServerQueryEndpoint>();
        if (cfg.Endpoints == null)
        {
            cfg.Endpoints = sanitizedEndpoints;
            changed = true;
        }
        else
        {
            HashSet<string> dedupe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (OpenServerQueryEndpoint ep in cfg.Endpoints)
            {
                if (ep == null)
                {
                    changed = true;
                    continue;
                }

                string token = ep.Token?.Trim() ?? string.Empty;
                if (!TryValidateToken(token, out string tokenErr))
                {
                    warnings.Add($"One endpoint dropped due to invalid token ({tokenErr}).");
                    changed = true;
                    continue;
                }

                if (!TryNormalizeEndpointUrl(ep.Domain, cfg, out string normalizedUrl, out string urlErr))
                {
                    warnings.Add($"One endpoint dropped due to invalid domain ({urlErr}).");
                    changed = true;
                    continue;
                }

                if (dedupe.Contains(normalizedUrl))
                {
                    changed = true;
                    continue;
                }

                dedupe.Add(normalizedUrl);
                sanitizedEndpoints.Add(new OpenServerQueryEndpoint
                {
                    Domain = normalizedUrl,
                    Token = token,
                    Enabled = ep.Enabled
                });

                if (sanitizedEndpoints.Count >= cfg.MaxEndpoints)
                {
                    warnings.Add("Endpoint list truncated to MaxEndpoints limit.");
                    changed = true;
                    break;
                }
            }

            if (sanitizedEndpoints.Count != cfg.Endpoints.Count)
            {
                changed = true;
            }

            cfg.Endpoints = sanitizedEndpoints;
        }

        return cfg;
    }

    private static bool TryNormalizeEndpointUrl(string input, OpenServerQueryConfig cfg, out string normalizedUrl, out string error)
    {
        normalizedUrl = string.Empty;

        string raw = (input ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            error = "Domain is empty.";
            return false;
        }

        if (!raw.Contains("://", StringComparison.Ordinal))
        {
            raw = "https://" + raw;
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri))
        {
            error = "Domain is not a valid absolute URL or hostname.";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            if (cfg.RequireHttps && !IsVsslLoopbackEndpoint(uri))
            {
                error = "Only HTTPS endpoints are allowed.";
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(uri.UserInfo))
        {
            error = "Username/password in URL is not allowed.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            error = "Query strings and fragments are not allowed in Domain.";
            return false;
        }

        string host = uri.IdnHost;
        if (host.Length == 0 || host.Length > 253 || !HostRegex.IsMatch(host))
        {
            error = "Domain host contains unsupported characters.";
            return false;
        }

        if (IPAddress.TryParse(host, out IPAddress? ip) && ip.AddressFamily == AddressFamily.Unspecified)
        {
            error = "Invalid IP address in domain.";
            return false;
        }

        string normalizedPath = uri.AbsolutePath;
        if (string.IsNullOrWhiteSpace(normalizedPath) || normalizedPath == "/")
        {
            normalizedPath = NormalizePath(cfg.DefaultPath);
        }
        else
        {
            normalizedPath = NormalizePath(normalizedPath);
        }

        if (normalizedPath.Contains("..", StringComparison.Ordinal))
        {
            error = "Path traversal segments are not allowed.";
            return false;
        }

        UriBuilder ub = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.ToLowerInvariant(),
            Host = host.ToLowerInvariant(),
            Path = normalizedPath,
            Fragment = string.Empty,
            Query = string.Empty
        };

        if (ub.Port == 443)
        {
            ub.Port = -1;
        }

        normalizedUrl = ub.Uri.AbsoluteUri.TrimEnd('/');
        error = string.Empty;
        return true;
    }

    private static string NormalizePath(string path)
    {
        string cleaned = string.IsNullOrWhiteSpace(path) ? DefaultIngressPath : path.Trim();

        int q = cleaned.IndexOf('?', StringComparison.Ordinal);
        if (q >= 0)
        {
            cleaned = cleaned.Substring(0, q);
        }

        int f = cleaned.IndexOf('#', StringComparison.Ordinal);
        if (f >= 0)
        {
            cleaned = cleaned.Substring(0, f);
        }

        cleaned = cleaned.Replace('\\', '/');

        if (!cleaned.StartsWith("/", StringComparison.Ordinal))
        {
            cleaned = "/" + cleaned;
        }

        while (cleaned.Contains("//", StringComparison.Ordinal))
        {
            cleaned = cleaned.Replace("//", "/", StringComparison.Ordinal);
        }

        if (cleaned.Length > 256)
        {
            cleaned = cleaned.Substring(0, 256);
        }

        return cleaned;
    }

    private static int Clamp(int value, int min, int max)
    {
        if (value < min)
        {
            return min;
        }

        if (value > max)
        {
            return max;
        }

        return value;
    }

    private static OpenServerQueryConfig CloneConfig(OpenServerQueryConfig src)
    {
        OpenServerQueryConfig dst = new OpenServerQueryConfig
        {
            Enabled = src.Enabled,
            PushIntervalSeconds = src.PushIntervalSeconds,
            RequestTimeoutSeconds = src.RequestTimeoutSeconds,
            RequireHttps = src.RequireHttps,
            RejectPrivateAddressTargets = src.RejectPrivateAddressTargets,
            DefaultDomain = src.DefaultDomain ?? string.Empty,
            DefaultPath = src.DefaultPath ?? DefaultIngressPath,
            MaxEndpoints = src.MaxEndpoints,
            IncludePlayers = src.IncludePlayers,
            IncludeOfflinePlayers = src.IncludeOfflinePlayers,
            MaxPlayersInPayload = src.MaxPlayersInPayload,
            IncludeChatMessages = src.IncludeChatMessages,
            MaxRecentChatMessages = src.MaxRecentChatMessages,
            MaxChatMessageLength = src.MaxChatMessageLength,
            IncludePlayerEvents = src.IncludePlayerEvents,
            MaxRecentPlayerEvents = src.MaxRecentPlayerEvents,
            Endpoints = new List<OpenServerQueryEndpoint>()
        };

        if (src.Endpoints != null)
        {
            for (int i = 0; i < src.Endpoints.Count; i++)
            {
                OpenServerQueryEndpoint ep = src.Endpoints[i];
                if (ep == null)
                {
                    continue;
                }

                dst.Endpoints.Add(new OpenServerQueryEndpoint
                {
                    Domain = ep.Domain ?? string.Empty,
                    Token = ep.Token ?? string.Empty,
                    Enabled = ep.Enabled
                });
            }
        }

        return dst;
    }

    private void SetEndpointSuccess(string domain)
    {
        lock (stateLock)
        {
            if (!endpointState.TryGetValue(domain, out EndpointRuntimeState? st))
            {
                st = new EndpointRuntimeState();
                endpointState[domain] = st;
            }

            st.LastAttemptUtc = DateTimeOffset.UtcNow;
            st.LastSuccessUtc = st.LastAttemptUtc;
            st.LastError = string.Empty;
            st.ConsecutiveFailures = 0;
        }
    }

    private void SetEndpointFailure(string domain, string error)
    {
        lock (stateLock)
        {
            if (!endpointState.TryGetValue(domain, out EndpointRuntimeState? st))
            {
                st = new EndpointRuntimeState();
                endpointState[domain] = st;
            }

            st.LastAttemptUtc = DateTimeOffset.UtcNow;
            st.LastError = TrimForLog(error, 200);
            st.ConsecutiveFailures++;
        }
    }

    private void MaybeLogEndpointFailure(string domain, string error)
    {
        lock (stateLock)
        {
            if (!endpointState.TryGetValue(domain, out EndpointRuntimeState? st))
            {
                return;
            }

            if (st.ConsecutiveFailures == 1 || st.ConsecutiveFailures % 10 == 0)
            {
                LogWarning("{0}: delivery failure for {1}. failCount={2}, reason={3}", ModName, domain, st.ConsecutiveFailures, TrimForLog(error, 180));
            }
        }
    }

    private static string ReadOptionalServerDescription(IServerConfig cfg)
    {
        string? value = null;
        try
        {
            value = cfg.GetType().GetProperty("ServerDescription")?.GetValue(cfg) as string;
        }
        catch
        {
        }

        if (!string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        return cfg.WelcomeMessage ?? string.Empty;
    }

    private static string TrimForLog(string value, int maxLen)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        string clean = value.Replace("\r", " ").Replace("\n", " ");
        if (clean.Length <= maxLen)
        {
            return clean;
        }

        return clean.Substring(0, maxLen) + "...";
    }

    private static string MaskToken(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return "<empty>";
        }

        if (token.Length <= 8)
        {
            return "********";
        }

        return token.Substring(0, 4) + new string('*', token.Length - 8) + token.Substring(token.Length - 4, 4);
    }

    private static string Fmt(DateTimeOffset value)
    {
        if (value == default)
        {
            return "-";
        }

        return value.ToString("O", CultureInfo.InvariantCulture);
    }

    private int SafeEndpointCount()
    {
        lock (configLock)
        {
            return config.Endpoints?.Count ?? 0;
        }
    }

    private void LogNotification(string format, params object[] args)
    {
        sapi?.Logger.Notification(format, args);
    }

    private void LogWarning(string format, params object[] args)
    {
        sapi?.Logger.Warning(format, args);
    }

    private void LogError(string format, params object[] args)
    {
        sapi?.Logger.Error(format, args);
    }

    private sealed class HostValidationCacheEntry
    {
        public bool Allowed;
        public DateTimeOffset ExpiresAt;
    }

    private sealed class EndpointRuntimeState
    {
        public DateTimeOffset LastAttemptUtc;
        public DateTimeOffset LastSuccessUtc;
        public string LastError = string.Empty;
        public int ConsecutiveFailures;
    }

    private sealed class ServerSnapshot
    {
        public string ModId { get; set; } = string.Empty;
        public string TimestampUtc { get; set; } = string.Empty;
        public long UnixTime { get; set; }
        public string Nonce { get; set; } = string.Empty;
        public ServerSnapshotBody Server { get; set; } = new ServerSnapshotBody();
        public List<PlayerSnapshotEntry> Players { get; set; } = new List<PlayerSnapshotEntry>();
        public List<PlayerEventEntry> PlayerEvents { get; set; } = new List<PlayerEventEntry>();
        public List<ChatMessageEntry> RecentChats { get; set; } = new List<ChatMessageEntry>();
    }

    private sealed class ServerSnapshotBody
    {
        public string Name { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string NetworkVersion { get; set; } = string.Empty;
        public string ApiVersion { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string WhitelistMode { get; set; } = string.Empty;
        public bool WhitelistEnforced { get; set; }
        public bool HasPassword { get; set; }
        public int PlayerCount { get; set; }
        public int OnlinePlayerCount { get; set; }
        public int MaxPlayers { get; set; }
        public string Description { get; set; } = string.Empty;
        public string WelcomeMessage { get; set; } = string.Empty;
        public bool Dedicated { get; set; }
        public string ServerIp { get; set; } = string.Empty;
        public int ServerPort { get; set; }
        public string WorldName { get; set; } = string.Empty;
        public int UptimeSeconds { get; set; }
    }

    private sealed class PlayerSnapshotEntry
    {
        public string PlayerUid { get; set; } = string.Empty;
        public string PlayerName { get; set; } = string.Empty;
        public int ClientId { get; set; }
        public bool IsOnline { get; set; }
        public bool IsPlaying { get; set; }
        public string ConnectionState { get; set; } = string.Empty;
        public int? PingMs { get; set; }
        public string DelayLevel { get; set; } = "unknown";
        public string Role { get; set; } = string.Empty;
        public string LastSeenUtc { get; set; } = string.Empty;
    }

    private sealed class PlayerEventEntry
    {
        public string TimestampUtc { get; set; } = string.Empty;
        public string EventType { get; set; } = string.Empty;
        public string PlayerName { get; set; } = string.Empty;
        public string PlayerUid { get; set; } = string.Empty;
        public string ConnectionState { get; set; } = string.Empty;
    }

    private sealed class ChatMessageEntry
    {
        public string TimestampUtc { get; set; } = string.Empty;
        public int ChannelId { get; set; }
        public string SenderName { get; set; } = string.Empty;
        public string SenderUid { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string Data { get; set; } = string.Empty;
    }
}
