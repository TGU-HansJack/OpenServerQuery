# OpenServerQuery (English)

OpenServerQuery is a server-side Vintage Story mod that pushes selected server status to configured HTTP(S) endpoints.

## Features

- Scheduled status push
- Optional real-time push on chat and player events
- Token-based authorization
- HMAC-SHA256 signature for payload verification
- Endpoint URL normalization and validation
- Optional private/internal address blocking

## Commands

- `/osq add <Token> [Domain]`
- `/osq remove [Domain|all]`
- `/osq list`
- `/osq reloadconfig`

## Configuration

Config file name: `openserverquery.json`

Common options:

- `Enabled`
- `PushIntervalSeconds`
- `RequestTimeoutSeconds`
- `RequireHttps`
- `RejectPrivateAddressTargets`
- `DefaultDomain`
- `DefaultPath`
- `Endpoints`

`Endpoints` item format:

```json
{
  "Domain": "https://example.com/api/osq/report",
  "Token": "your_token_here",
  "Enabled": true
}
```

## Build

From project source directory:

```bash
cd src
dotnet build -c Release
```

Build output is generated under `Release/`.

## Install

Install one of these into your server mods folder:

- `Release/OpenServerQuery.zip`
- `Release/OpenServerQuery/`

Do not install the project root directly.
