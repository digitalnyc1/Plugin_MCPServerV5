# Plugin_MCPServerV5

A [Genie 5](https://github.com/GenieClient/Genie5) plugin that hosts a minimal [Model Context Protocol](https://modelcontextprotocol.io/) (MCP) server inside the Genie client. AI clients (Copilot, Claude, etc.) can read DragonRealms game output, send commands, and query Genie variables. It's a port of the Genie 4 `Plugin_MCPServer`, with the same tools and arguments.

The server speaks JSON-RPC 2.0 over HTTP POST (protocol version `2025-03-26`) and uses `System.Net.HttpListener`. There is no SSE/streaming support.

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) or later (to build). The plugin targets `net10.0`, the same as Genie 5.
- Genie 5 with the plugin system (host version 5.0 or later).
- Genie 5 set to identify itself as Wrayth. Run `#config frontend wrayth` in Genie 5, then reconnect. By default Genie 5 identifies itself as `GENIE`, and DragonRealms then leaves out the `<d cmd='...'>` link markup that holds item IDs (for example `get #id in #id` and `shop #id`). Without that markup, `list_items` returns no items and the XML output has no IDs. `STORM`/`STORMFRONT` don't work for this. Genie 4 always identifies as Wrayth, so it doesn't need this setting. If you connect through Lich, Lich handles the login, so Lich must be the one that identifies as Wrayth.

## Build

```sh
dotnet build -c Release
```

Output: `bin/Release/net10.0/Plugin_MCPServerV5.dll`.

The project references the Genie 5 plugin contract (`Genie.Plugins.Abstractions`) from a committed copy in `lib/`, so no NuGet feed is required.

## Install

Copy `Plugin_MCPServerV5.dll` into your Genie 5 plugins folder:

- **Windows:** `%APPDATA%\Genie5\Plugins\`
- **macOS:** `~/Library/Application Support/Genie5/Plugins/`
- **Linux:** `~/.local/share/Genie5/Plugins/` (or `$XDG_DATA_HOME/Genie5/Plugins/`)

Then reconnect (plugins load on connect), use **Plugins → Load → Plugin_MCPServerV5.dll**, or type `#plugin load Plugin_MCPServerV5`. The server starts on load and echoes the listening address.

Type `/mcpserver` to echo the endpoint again.

To update the plugin, close Genie 5 before replacing the DLL. Genie loads every DLL in the Plugins folder at startup and keeps the file locked while it's loaded, and an unloaded plugin's file can stay locked until .NET garbage-collects it.

## Configuration

The plugin reads these Genie variables when the server starts. Unset variables use the default.

| Variable | Default | Description |
|---|---|---|
| `MCPServer.Host` | `localhost` | Host to bind. `0.0.0.0`, `*` or `+` bind all interfaces (may require admin rights/URL ACL on Windows). |
| `MCPServer.Port` | `8765` | TCP port. |
| `MCPServer.Endpoint` | `mcp` | URL path. |

Endpoint: `http://{Host}:{Port}/{Endpoint}/`, for example `http://localhost:8765/mcp/`.

The listener is bound only at startup. To change it, set a variable (for example `#var MCPServer.Port 9000`), then type `/mcpserver restart` or reload the plugin.

## Tools

| Tool | Arguments | Description |
|---|---|---|
| `read_game_text` | `sinceId` (int, default 0), `maxLines` (int, 1-2000, default: no limit), `source` (`text`, `xml`, `all`; default `text`), `window` (string, default `main`), `includeAllWindows` (bool, default false), `waitForPrompt` (bool, default false), `timeoutMs` (int, max 60000) | Returns buffered lines as `[id] text` (`all` adds `(source:window)`), ending with `lastId=N`. If earlier lines were dropped, adds `truncated=true firstId=N`. Pass `lastId` as `sinceId` to poll for new output. With `waitForPrompt: true`, waits up to `timeoutMs` (default 5000) for a settled prompt after `sinceId` and adds `promptReceived=true/false`. Without it, `timeoutMs` (default 0) waits for any new line after `sinceId`. |
| `send_command` | `command` (string, required), `waitForReply` (bool, default true), `timeoutMs` (int, default 5000, max 60000), `waitForRoundtime` (bool, default false; waits for roundtime to reach 0 before sending), `source`, `window` (string, default `main`), `includeAllWindows` (bool, default false) | Sends a command as if typed. Sends are serialized, so concurrent calls each get their own reply. By default waits for a settled prompt (the prompt is the newest text line and nothing arrives for about 300 ms) and returns the reply lines, `promptReceived=true/false`, and `lastId=N`. If the timeout passes first, returns what was received. With `waitForReply: false`, returns `Sent: <command>` immediately. |
| `list_items` | `command` (string, required), `timeoutMs` (int, default 5000) | Sends an inventory command such as `INV LIST`, waits for a settled prompt, and returns `{"items":[{"id","container","name"}],"promptReceived","lastId"}` parsed from the XML stream. Only container listings have item tags; worn-item lists from `INV` return no items. Serialized with other sends. |
| `get_status` | none | Returns `{"roundtime":N,"ready":bool,"lastId":N}`. `roundtime` is the seconds remaining; `ready` is true when it is 0. This is the preferred roundtime source. |
| `get_variable` | `name` (string, required) | Returns a Genie variable's value, using the name without `$`. Hand variables: `lefthand`, `righthand`, `lefthandnoun`, `lefthandid`, `righthandnoun`, `righthandid`. An empty `lefthand`/`righthand` returns `Empty`; the noun and ID variables return an empty string. `MCPServer.roundtime` returns the same seconds as `get_status`. |
| `clear_game_text` | none | Clears the buffer. Not needed for normal use; poll with `sinceId` instead. |

Invalid argument types return JSON-RPC error `-32602`. Out-of-range `maxLines` and `timeoutMs` values are clamped.

Supported MCP methods: `initialize`, `ping`, `tools/list`, `tools/call`. Notifications are accepted (HTTP 202) and batches are supported.

## Behavior notes

- Game text (`OnGameText`) and raw XML (`OnXml`) are buffered in memory, up to the latest 2000 lines. Text lines record the stream they came from; the main window is `main`, and stream windows use their stream name (for example `thoughts` or `logons`). The `window` filter applies to text lines only; XML lines are not filtered by window. `window` defaults to `main`; use `includeAllWindows: true` to see every window.
- Genie 5 reports prompts through the `OnPrompt` hook rather than as text, so the plugin adds each prompt (`>`, `R>`, and so on, from `$prompt`) to the buffer as a `main` text line.
- XML lines are the raw network-read chunks, so a tag can be split across two lines. `list_items` joins the reply's chunks before matching, so split item tags are still found.
- Commands go through Genie 5's typed-input path on the game thread, the same as a line typed in the command bar (aliases, `#` commands and plugin `OnInput` hooks apply). They don't count as typed input for Genie's auto-reconnect check.
- `send_command` and `list_items` share one gate, so commands run one at a time and each reply is read from its own baseline. This adds about 300 ms per command because the prompt must settle for that long.
- Roundtime comes from Genie's `$roundtime`, read at each prompt. Genie already corrects it for server clock skew and adds your `RoundTimeOffset` setting, so it can be a second or so longer than the game's `Roundtime: N sec.`
- Buffering stops when the plugin is disabled; the server keeps running. Unloading the plugin stops the server.
- There is no authentication. Keep the host on `localhost` unless you trust the network, since `send_command` can control your character.
- Stay at the keyboard while an AI client is connected. DragonRealms' [scripting policy](https://elanthipedia.play.net/Policy:Scripting_policy) requires you to remain responsive, and the Genie 5 plugin contract says plugins must not run automation while you're away. See Genie 5's `docs/POLICY.md`.

## Client configuration

Visual Studio (`.mcp.json`) or VS Code (`.vscode/mcp.json`):

```json
{
  "servers": {
    "genie": {
      "type": "http",
      "url": "http://localhost:8765/mcp/"
    }
  }
}
```

## Testing

With Genie running and connected, ask your AI client to "read the latest game text" or "send the command `look`".

Or call the server directly:

```powershell
Invoke-RestMethod -Uri http://localhost:8765/mcp/ -Method Post -ContentType application/json -Body '{"jsonrpc":"2.0","id":1,"method":"tools/list"}'
```

## License

[MIT](LICENSE.txt)
