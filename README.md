# OpenServerQuery

OpenServerQuery 是一个 Vintage Story 服务器端模组，用于把服务器状态推送到你配置好的 HTTP(S) 端点。

## 功能

- 定时推送服务器状态
- 支持聊天和玩家事件的实时推送
- Token 认证
- HMAC-SHA256 签名校验
- 端点地址归一化与校验
- 默认阻止内网/私网目标

## 指令

- `/osq add <Token> [Domain]`
- `/osq remove [Domain|all]`
- `/osq list`
- `/osq reloadconfig`

说明：

- `add`：新增或更新一个端点，`Domain` 可填完整 URL 或主机名
- `remove`：删除指定端点，`all` 表示删除全部端点
- `list`：查看当前配置的端点和运行状态
- `reloadconfig`：从磁盘重新加载 `openserverquery.json`

## 配置

配置文件名：`openserverquery.json`

常用配置项：

- `Enabled`
- `PushIntervalSeconds`
- `RequestTimeoutSeconds`
- `RequireHttps`
- `RejectPrivateAddressTargets`
- `DefaultDomain`
- `DefaultPath`
- `MaxEndpoints`
- `IncludePlayers`
- `IncludeOfflinePlayers`
- `MaxPlayersInPayload`
- `IncludeChatMessages`
- `MaxRecentChatMessages`
- `MaxChatMessageLength`
- `IncludePlayerEvents`
- `MaxRecentPlayerEvents`
- `Endpoints`

默认值：

- `Enabled`: `true`
- `PushIntervalSeconds`: `60`
- `RequestTimeoutSeconds`: `8`
- `RequireHttps`: `true`
- `RejectPrivateAddressTargets`: `true`
- `DefaultPath`: `/api/osq/report`
- `MaxEndpoints`: `32`
- `IncludePlayers`: `true`
- `IncludeOfflinePlayers`: `true`
- `MaxPlayersInPayload`: `256`
- `IncludeChatMessages`: `true`
- `MaxRecentChatMessages`: `120`
- `MaxChatMessageLength`: `300`
- `IncludePlayerEvents`: `true`
- `MaxRecentPlayerEvents`: `120`

`Endpoints` 示例：

```json
{
  "Domain": "https://example.com/api/osq/report",
  "Token": "your_token_here",
  "Enabled": true
}
```

完整示例：

```json
{
  "Enabled": true,
  "PushIntervalSeconds": 60,
  "RequestTimeoutSeconds": 8,
  "RequireHttps": true,
  "RejectPrivateAddressTargets": true,
  "DefaultDomain": "",
  "DefaultPath": "/api/osq/report",
  "MaxEndpoints": 32,
  "IncludePlayers": true,
  "IncludeOfflinePlayers": true,
  "MaxPlayersInPayload": 256,
  "IncludeChatMessages": true,
  "MaxRecentChatMessages": 120,
  "MaxChatMessageLength": 300,
  "IncludePlayerEvents": true,
  "MaxRecentPlayerEvents": 120,
  "Endpoints": [
    {
      "Domain": "https://example.com/api/osq/report",
      "Token": "your_token_here",
      "Enabled": true
    }
  ]
}
```

## 构建

```bash
cd src
dotnet build -c Release
```

本地构建需要可用的 Vintage Story API 依赖 DLL。`OpenServerQuery.csproj` 已支持通过 `VINTAGE_STORY` 环境变量指定依赖目录。

## 安装

安装以下任一内容到服务器模组目录：

- `Release/OpenServerQuery.zip`
- `Release/OpenServerQuery/`

不要直接安装项目根目录。

## 说明

- 默认只允许 HTTPS
- 默认不允许带查询串、片段、用户名密码的 URL
- 端点 Token 会在列表中打码
- 载荷会使用 HMAC-SHA256 签名

英文版说明见 `README.en`。
