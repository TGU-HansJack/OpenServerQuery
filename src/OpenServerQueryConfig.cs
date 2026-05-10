using System.Collections.Generic;

namespace OpenServerQuery;

public sealed class OpenServerQueryConfig
{
    public bool Enabled { get; set; } = true;

    public int PushIntervalSeconds { get; set; } = 60;

    public int RequestTimeoutSeconds { get; set; } = 8;

    public bool RequireHttps { get; set; } = true;

    public bool RejectPrivateAddressTargets { get; set; } = true;

    public string DefaultDomain { get; set; } = "";

    public string DefaultPath { get; set; } = "/api/osq/report";

    public int MaxEndpoints { get; set; } = 32;

    public bool IncludePlayers { get; set; } = true;

    public bool IncludeOfflinePlayers { get; set; } = true;

    public int MaxPlayersInPayload { get; set; } = 256;

    public bool IncludeChatMessages { get; set; } = true;

    public int MaxRecentChatMessages { get; set; } = 120;

    public int MaxChatMessageLength { get; set; } = 300;

    public bool IncludePlayerEvents { get; set; } = true;

    public int MaxRecentPlayerEvents { get; set; } = 120;

    public List<OpenServerQueryEndpoint> Endpoints { get; set; } = new List<OpenServerQueryEndpoint>();
}

public sealed class OpenServerQueryEndpoint
{
    public string Domain { get; set; } = "";

    public string Token { get; set; } = "";

    public bool Enabled { get; set; } = true;
}
