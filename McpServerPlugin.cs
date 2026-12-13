using Genie.Plugins;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Plugin_MCPServerV5;

/// <summary>
/// Genie 5 plugin hosting a minimal MCP server (JSON-RPC over HTTP POST) that exposes game text and command sending.
/// Endpoint: http://{MCPServer.Host}:{MCPServer.Port}/{MCPServer.Endpoint} (defaults: localhost, 8765, mcp).
/// Type /mcpserver to show the endpoint, or /mcpserver restart to rebind after changing those variables.
/// </summary>
public sealed class McpServerPlugin : IGeniePlugin
{
    private const int MaxBufferLines = 2000;
    private const string ProtocolVersion = "2025-03-26";
    private const int DefaultTimeoutMs = 5000;
    private const int MaxTimeoutMs = 60000;
    private const string RoundtimeVariable = "MCPServer.roundtime";
    private const string SlashCommand = "/mcpserver";
    private const int ReplySettleMs = 300;

    // Nested containers add a suffix after the container id, e.g. "get #1 in #2 in a watery portal".
    private static readonly Regex ItemRegex = new(@"<d cmd=['""]get #(\d+) in #(\d+)[^'""]*['""]>([^<]*)</d>", RegexOptions.Compiled);

    private IPluginHost? _host;
    private Action<string>? _sendInput;
    private bool _enabled = true;

    private readonly object _serverLock = new();
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;

    private readonly object _lock = new();
    private readonly List<GameLine> _buffer = new();
    private long _nextId = 1;
    private long _lastPromptId;
    private long _lastTextId;
    private long _roundtimeEndTicks;    // Environment.TickCount64 when roundtime ends
    private readonly SemaphoreSlim _commandGate = new(1, 1); // one command in flight at a time

    public string Id => "genie.mcpserver";
    public string Name => "MCP Server";
    public string Version => "1.0";
    public string Author => "Plugin_MCPServerV5";
    public string Description => "Runs an MCP server so AI clients can read DragonRealms game text and send commands.";
    public string MinHostVersion => "5.0.0";

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public void Initialize(IPluginHost host)
    {
        _host = host;
        _sendInput = ResolveSender(host);
        StartServer();
    }

    public void Shutdown()
    {
        StopServer();
        _sendInput = null;
        _host = null;
    }

    public string? OnGameText(string text, string stream)
    {
        if (_enabled && !string.IsNullOrWhiteSpace(text))
            AddLine("text", WindowName(stream), text.TrimEnd('\r', '\n'), false);
        return text;
    }

    public string? OnInput(string input)
    {
        var trimmed = input.Trim();
        if (!trimmed.StartsWith(SlashCommand, StringComparison.OrdinalIgnoreCase)) return input;
        if (trimmed.Length > SlashCommand.Length && !char.IsWhiteSpace(trimmed[SlashCommand.Length])) return input;
        var arg = trimmed[SlashCommand.Length..].Trim();

        if (arg.Equals("restart", StringComparison.OrdinalIgnoreCase))
        {
            StopServer();
            StartServer();
        }
        else
        {
            lock (_serverLock)
                _host?.Echo(_listener is { IsListening: true }
                    ? $"MCP Server listening at {Endpoint()}"
                    : "MCP Server is not running. Type /mcpserver restart to start it.");
        }
        return null;
    }

    public void OnXml(string xml)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(xml)) return;
        AddLine("xml", null, xml.TrimEnd('\r', '\n'), false);
    }

    public void OnCommandSent(string command) { }

    // Genie 5 delivers prompts only through this hook (never as a text line), so the
    // prompt indicator is buffered here as a main-window text line.
    public void OnPrompt()
    {
        if (!_enabled) return;
        var host = _host;
        if (host == null) return;
        var indicator = host.GetVariable("prompt");
        lock (_lock)
        {
            // $roundtime is re-mirrored by Genie on every prompt, already corrected for server clock skew.
            _roundtimeEndTicks = int.TryParse(host.GetVariable("roundtime"), out var rt) && rt > 0
                ? Environment.TickCount64 + rt * 1000L
                : 0;
            AddLineLocked("text", null, string.IsNullOrWhiteSpace(indicator) ? ">" : indicator.Trim(), true);
        }
    }

    public void OnVariableChanged(string name, string value) { }

    private static string? WindowName(string stream) =>
        string.IsNullOrEmpty(stream) || stream.Equals("main", StringComparison.OrdinalIgnoreCase) ? null : stream;

    // IPluginHost.SendCommand runs the command on the calling thread, but tools run on HTTP
    // threads. Genie 5's public ProcessInput posts typed input to the game thread, so use it when present.
    private static Action<string> ResolveSender(IPluginHost host)
    {
        var method = host.GetType().GetMethod("ProcessInput", BindingFlags.Public | BindingFlags.Instance,
            null, new[] { typeof(string), typeof(string) }, null);
        if (method == null) return host.SendCommand;
        return command => method.Invoke(host, new object?[] { command, null });
    }

    private void Send(string command)
    {
        var send = _sendInput ?? throw new InvalidOperationException("Host not initialized");
        try { send(command); }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
        }
    }

    private void AddLine(string source, string? window, string text, bool isPrompt)
    {
        lock (_lock) AddLineLocked(source, window, text, isPrompt);
    }

    // Caller must hold _lock.
    private void AddLineLocked(string source, string? window, string text, bool isPrompt)
    {
        var id = _nextId++;
        _buffer.Add(new GameLine(id, DateTime.UtcNow, source, window, text));
        if (source == "text") _lastTextId = id;
        if (isPrompt) _lastPromptId = id;
        if (_buffer.Count > MaxBufferLines)
            _buffer.RemoveRange(0, _buffer.Count - MaxBufferLines);
        Monitor.PulseAll(_lock);
    }

    // Caller must hold _lock.
    private long RoundtimeRemaining()
    {
        var remainingMs = _roundtimeEndTicks - Environment.TickCount64;
        return remainingMs <= 0 ? 0 : (remainingMs + 999) / 1000;
    }

    // Caller must hold _lock. Returns matching lines after sinceId (the newest maxLines if set),
    // whether earlier lines were dropped, and the id of the first line returned.
    private (List<GameLine> Lines, bool Truncated, long FirstId) Query(long sinceId, int? maxLines, string source, string? window)
    {
        var firstAvailable = _buffer.Count > 0 ? _buffer[0].Id : _nextId;
        var truncated = sinceId + 1 < firstAvailable;
        var lines = _buffer.Where(l => l.Id > sinceId && Matches(l, source, window)).ToList();
        if (maxLines is int max && lines.Count > max)
        {
            lines = lines.GetRange(lines.Count - max, max);
            truncated = true;
        }
        return (lines, truncated, lines.Count > 0 ? lines[0].Id : firstAvailable);
    }

    // Window filters apply to text lines only; unnamed text is the main window.
    private static bool Matches(GameLine line, string source, string? window) =>
        (source == "all" || line.Source == source) &&
        (window is null || line.Source != "text" || string.Equals(line.Window ?? "main", window, StringComparison.OrdinalIgnoreCase));

    private static string FormatLines(IEnumerable<GameLine> lines, string source)
    {
        var sb = new StringBuilder();
        foreach (var l in lines)
        {
            sb.Append('[').Append(l.Id).Append("] ");
            if (source == "all")
                sb.Append('(').Append(l.Source).Append(l.Window is null ? "" : ":" + l.Window).Append(") ");
            sb.AppendLine(l.Text);
        }
        return sb.ToString();
    }

    // Sends a command and waits for the prompt that ends its reply, or until timeoutMs passes.
    // Returns the buffer id from before the send; lines with a larger id belong to the reply.
    private (long BaselineId, bool PromptReceived) SendAndWaitForPrompt(string command, int timeoutMs, bool waitForRoundtime)
    {
        long baseline;
        lock (_lock)
        {
            while (waitForRoundtime && RoundtimeRemaining() > 0)
                Monitor.Wait(_lock, 250);
            baseline = _nextId - 1;
        }

        Send(command);

        lock (_lock) return (baseline, WaitForPromptLocked(baseline, timeoutMs));
    }

    // Caller must hold _lock. Returns true once a prompt after baselineId is the newest text line and
    // no line has arrived for ReplySettleMs. Text after the prompt keeps the wait going; the XML chunk
    // carrying the prompt arrives just after it, so XML alone doesn't.
    private bool WaitForPromptLocked(long baselineId, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var seenId = _nextId;
        var quietSince = Environment.TickCount64;
        while (true)
        {
            var now = Environment.TickCount64;
            if (_nextId != seenId)
            {
                seenId = _nextId;
                quietSince = now;
            }
            if (_lastPromptId > baselineId && _lastTextId <= _lastPromptId && now - quietSince >= ReplySettleMs)
                return true;
            var remaining = deadline - now;
            if (remaining <= 0) return false;
            Monitor.Wait(_lock, (int)Math.Min(remaining, ReplySettleMs));
        }
    }

    // Caller must hold _lock. Waits until a line matching the filters arrives after baselineId, or timeoutMs passes.
    private void WaitForLinesLocked(long baselineId, int timeoutMs, string source, string? window)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Query(baselineId, null, source, window).Lines.Count == 0)
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) return;
            Monitor.Wait(_lock, (int)remaining);
        }
    }

    // Runs one command at a time, so each reply is read from its own baseline.
    private JsonObject Serialized(Func<JsonObject> action)
    {
        _commandGate.Wait();
        try { return action(); }
        finally { _commandGate.Release(); }
    }

    // Text defaults to the main window. An explicit window or includeAllWindows changes that.
    private static string? WindowFilter(JsonObject? args)
    {
        var window = ArgString(args, "window");
        if (!string.IsNullOrWhiteSpace(window)) return window;
        return ArgBool(args, "includeAllWindows") == true ? null : "main";
    }

    private int Port()
    {
        return int.TryParse(_host?.GetVariable("MCPServer.Port"), out var p) && p > 0 ? p : 8765;
    }

    private string EndpointPath()
    {
        var path = (_host?.GetVariable("MCPServer.Endpoint") ?? "").Trim('/', ' ');
        return path.Length == 0 ? "mcp" : path;
    }

    private string HostName()
    {
        var h = (_host?.GetVariable("MCPServer.Host") ?? "").Trim();
        if (h.Length == 0) return "localhost";
        return h is "0.0.0.0" or "*" or "+" ? "+" : h;
    }

    private string Endpoint() => $"http://{HostName()}:{Port()}/{EndpointPath()}/";

    private void StartServer()
    {
        lock (_serverLock)
        {
            if (_listener != null) return;
            var endpoint = Endpoint();
            var listener = new HttpListener();
            try
            {
                listener.Prefixes.Add(endpoint);
                listener.Start();
            }
            catch (Exception ex)
            {
                listener.Close();
                _host?.Echo("MCP Server failed to start: " + ex.Message);
                return;
            }
            _listener = listener;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _ = Task.Run(() => AcceptLoop(listener, token));
            _host?.Echo($"MCP Server started at {endpoint}");
        }
    }

    private void StopServer()
    {
        lock (_serverLock)
        {
            try
            {
                _cts?.Cancel();
                _listener?.Close();
            }
            catch { }
            _cts?.Dispose();
            _cts = null;
            _listener = null;
        }
    }

    private async Task AcceptLoop(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync(); }
            catch { break; }
            _ = Task.Run(() => HandleRequest(ctx));
        }
    }

    private async Task HandleRequest(HttpListenerContext ctx)
    {
        try
        {
            if (ctx.Request.HttpMethod != "POST")
            {
                ctx.Response.StatusCode = 405;
                ctx.Response.Close();
                return;
            }

            string body;
            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                body = await reader.ReadToEndAsync();

            JsonNode? root = JsonNode.Parse(body);
            JsonNode? result;
            if (root is JsonArray batch)
            {
                var arr = new JsonArray();
                foreach (var item in batch)
                {
                    var r = Process(item);
                    if (r != null) arr.Add(r);
                }
                result = arr.Count > 0 ? arr : null;
            }
            else
            {
                result = Process(root);
            }

            if (result == null)
            {
                ctx.Response.StatusCode = 202;
                ctx.Response.Close();
                return;
            }

            var bytes = Encoding.UTF8.GetBytes(result.ToJsonString());
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
        catch
        {
            try { ctx.Response.StatusCode = 400; ctx.Response.Close(); } catch { }
        }
    }

    private JsonNode? Process(JsonNode? req)
    {
        if (req is not JsonObject obj) return Error(null, -32600, "Invalid request");
        var id = obj["id"]?.DeepClone();
        var method = obj["method"]?.GetValue<string>();
        var p = obj["params"] as JsonObject;

        if (id == null) return null; // notification

        try
        {
            switch (method)
            {
                case "initialize":
                    return Ok(id, new JsonObject
                    {
                        ["protocolVersion"] = ProtocolVersion,
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                        ["serverInfo"] = new JsonObject { ["name"] = "Plugin_MCPServerV5", ["version"] = Version }
                    });
                case "ping":
                    return Ok(id, new JsonObject());
                case "tools/list":
                    return Ok(id, new JsonObject { ["tools"] = ToolList() });
                case "tools/call":
                    return Ok(id, CallTool(p?["name"]?.GetValue<string>(), p?["arguments"] as JsonObject));
                default:
                    return Error(id, -32601, "Method not found: " + method);
            }
        }
        catch (InvalidParamsException ex)
        {
            return Error(id, -32602, ex.Message);
        }
        catch (Exception ex)
        {
            return Error(id, -32603, ex.Message);
        }
    }

    private static JsonObject Tool(string name, string desc, JsonObject props, params string[] required)
    {
        var req = new JsonArray();
        foreach (var r in required) req.Add(r);
        return new JsonObject
        {
            ["name"] = name,
            ["description"] = desc,
            ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = req }
        };
    }

    private static JsonObject Prop(string type, string desc) => new() { ["type"] = type, ["description"] = desc };

    private static JsonArray ToolList() => new()
    {
        Tool("read_game_text",
            "Read buffered game output from DragonRealms. Returns lines with id greater than sinceId. To poll, pass the lastId from the previous response as sinceId. To wait for new output, use waitForPrompt or timeoutMs. truncated=true means lines were dropped before firstId.",
            new JsonObject
            {
                ["sinceId"] = Prop("integer", "Only return lines with id greater than this. Default 0."),
                ["maxLines"] = Prop("integer", "Maximum lines to return; the newest are kept. Clamped to 1-2000. Default: no limit."),
                ["source"] = Prop("string", "'text' (game text and prompts), 'xml' (raw XML stream chunks) or 'all'. Default 'text'."),
                ["window"] = Prop("string", "Text lines from this game window: 'main' (default) or a stream name such as 'inv' or 'logons'. XML lines are not filtered by window."),
                ["includeAllWindows"] = Prop("boolean", "Include text from every window, not only main. Default false."),
                ["waitForPrompt"] = Prop("boolean", "Wait for the next prompt after sinceId, then return. Adds promptReceived. Default false."),
                ["timeoutMs"] = Prop("integer", "How long to wait. With waitForPrompt, the wait for the prompt (default 5000). Otherwise, the wait for a matching new line (default 0, return now). Clamped to 0-60000.")
            }),
        Tool("send_command",
            "Send a command to the game as if typed by the user. By default waits for the game prompt that ends the reply and returns the reply lines, promptReceived and lastId. Commands are sent one at a time, so each reply belongs to its own command.",
            new JsonObject
            {
                ["command"] = Prop("string", "The command text to send."),
                ["waitForReply"] = Prop("boolean", "If false, return 'Sent: <command>' immediately. Default true."),
                ["timeoutMs"] = Prop("integer", "How long to wait for the prompt before returning what was received. Clamped to 0-60000. Default 5000."),
                ["waitForRoundtime"] = Prop("boolean", "Wait for roundtime to end before sending. Default false."),
                ["source"] = Prop("string", "Reply source: 'text', 'xml' or 'all'. Default 'text'."),
                ["window"] = Prop("string", "Text lines from this game window: 'main' (default) or a stream name such as 'inv'."),
                ["includeAllWindows"] = Prop("boolean", "Include reply text from every window, not only main. Default false.")
            },
            "command"),
        Tool("list_items",
            "Send an inventory command (for example 'INV CLOTHS FULL') and return the items it lists as {id, container, name}.",
            new JsonObject
            {
                ["command"] = Prop("string", "The inventory command to send."),
                ["timeoutMs"] = Prop("integer", "How long to wait for the prompt. Clamped to 0-60000. Default 5000.")
            },
            "command"),
        Tool("clear_game_text", "Clear the buffered game output. Not needed for normal use; poll with sinceId instead.", new JsonObject()),
        Tool("get_variable", "Get a Genie variable value by name, without '$'. Hand variables: lefthand, righthand, lefthandnoun, lefthandid, righthandnoun, righthandid. 'MCPServer.roundtime' returns the same seconds as get_status roundtime.",
            new JsonObject { ["name"] = Prop("string", "Variable name, for example lefthand.") }, "name"),
        Tool("get_status", "Get roundtime (seconds remaining), ready (true when roundtime is 0) and lastId. Preferred roundtime source; get_variable 'MCPServer.roundtime' returns the same value.", new JsonObject())
    };

    private JsonObject CallTool(string? name, JsonObject? args)
    {
        switch (name)
        {
            case "read_game_text":
                return ReadGameText(args);
            case "send_command":
                return SendCommandTool(args);
            case "list_items":
                return ListItemsTool(args);
            case "get_status":
                lock (_lock)
                {
                    var remaining = RoundtimeRemaining();
                    return TextResult(new JsonObject
                    {
                        ["roundtime"] = remaining,
                        ["ready"] = remaining == 0,
                        ["lastId"] = _nextId - 1
                    }.ToJsonString());
                }
            case "clear_game_text":
                lock (_lock) _buffer.Clear();
                return TextResult("Cleared");
            case "get_variable":
                {
                    var v = ArgString(args, "name");
                    var host = _host;
                    if (string.IsNullOrWhiteSpace(v) || host == null) return TextResult("name is required", true);
                    if (v == RoundtimeVariable)
                        lock (_lock) return TextResult(RoundtimeRemaining().ToString());
                    return TextResult(host.GetVariable(v) ?? "");
                }
            default:
                return TextResult("Unknown tool: " + name, true);
        }
    }

    private JsonObject ReadGameText(JsonObject? args)
    {
        var sinceId = Math.Max(0, ArgLong(args, "sinceId") ?? 0);
        var maxLines = MaxLinesArg(args);
        var source = ArgSource(args);
        var window = WindowFilter(args);
        var waitForPrompt = ArgBool(args, "waitForPrompt") ?? false;
        var timeoutMs = TimeoutArg(args, waitForPrompt ? DefaultTimeoutMs : 0);
        lock (_lock)
        {
            bool? promptReceived = null;
            if (waitForPrompt)
                promptReceived = WaitForPromptLocked(sinceId, timeoutMs);
            else
                WaitForLinesLocked(sinceId, timeoutMs, source, window);

            var (lines, truncated, firstId) = Query(sinceId, maxLines, source, window);
            var sb = new StringBuilder(FormatLines(lines, source));
            if (truncated) sb.Append("truncated=true firstId=").Append(firstId).AppendLine();
            if (promptReceived is bool prompt) sb.Append("promptReceived=").Append(prompt ? "true" : "false").AppendLine();
            sb.Append("lastId=").Append(_nextId - 1);
            return TextResult(sb.ToString());
        }
    }

    private JsonObject SendCommandTool(JsonObject? args)
    {
        var cmd = ArgString(args, "command");
        if (string.IsNullOrWhiteSpace(cmd)) return TextResult("command is required", true);
        if (_host == null) return TextResult("Host not initialized", true);
        var waitForReply = ArgBool(args, "waitForReply") ?? true;
        var timeoutMs = TimeoutArg(args);
        var waitForRoundtime = ArgBool(args, "waitForRoundtime") ?? false;
        var source = ArgSource(args);
        var window = WindowFilter(args);
        return Serialized(() =>
        {
            if (!waitForReply)
            {
                Send(cmd);
                return TextResult("Sent: " + cmd);
            }
            var (baseline, promptReceived) = SendAndWaitForPrompt(cmd, timeoutMs, waitForRoundtime);
            lock (_lock)
            {
                var sb = new StringBuilder(FormatLines(Query(baseline, null, source, window).Lines, source));
                sb.Append("promptReceived=").Append(promptReceived ? "true" : "false").AppendLine();
                sb.Append("lastId=").Append(_nextId - 1);
                return TextResult(sb.ToString());
            }
        });
    }

    private JsonObject ListItemsTool(JsonObject? args)
    {
        var cmd = ArgString(args, "command");
        if (string.IsNullOrWhiteSpace(cmd)) return TextResult("command is required", true);
        if (_host == null) return TextResult("Host not initialized", true);
        var timeoutMs = TimeoutArg(args);
        return Serialized(() =>
        {
            var (baseline, promptReceived) = SendAndWaitForPrompt(cmd, timeoutMs, false);
            lock (_lock)
            {
                // XML arrives in network-read chunks that can split a tag, so match across the joined reply.
                var xml = string.Concat(Query(baseline, null, "xml", null).Lines.Select(l => l.Text));
                var items = new JsonArray();
                foreach (Match m in ItemRegex.Matches(xml))
                    items.Add(new JsonObject
                    {
                        ["id"] = long.Parse(m.Groups[1].Value),
                        ["container"] = long.Parse(m.Groups[2].Value),
                        ["name"] = WebUtility.HtmlDecode(m.Groups[3].Value)
                    });
                return TextResult(new JsonObject
                {
                    ["items"] = items,
                    ["promptReceived"] = promptReceived,
                    ["lastId"] = _nextId - 1
                }.ToJsonString());
            }
        });
    }

    private static long? ArgLong(JsonObject? args, string name)
    {
        var node = args?[name];
        if (node == null) return null;
        if (node is JsonValue value && value.TryGetValue<long>(out var result)) return result;
        throw new InvalidParamsException($"'{name}' must be an integer.");
    }

    private static string? ArgString(JsonObject? args, string name)
    {
        var node = args?[name];
        if (node == null) return null;
        if (node is JsonValue value && value.TryGetValue<string>(out var result)) return result;
        throw new InvalidParamsException($"'{name}' must be a string.");
    }

    private static bool? ArgBool(JsonObject? args, string name)
    {
        var node = args?[name];
        if (node == null) return null;
        if (node is JsonValue value && value.TryGetValue<bool>(out var result)) return result;
        throw new InvalidParamsException($"'{name}' must be a boolean.");
    }

    private static string ArgSource(JsonObject? args)
    {
        var source = ArgString(args, "source") ?? "text";
        if (source is not ("text" or "xml" or "all"))
            throw new InvalidParamsException("'source' must be 'text', 'xml' or 'all'.");
        return source;
    }

    private static int? MaxLinesArg(JsonObject? args) =>
        ArgLong(args, "maxLines") is long n ? (int)Math.Clamp(n, 1, MaxBufferLines) : null;

    private static int TimeoutArg(JsonObject? args, int fallback = DefaultTimeoutMs) =>
        (int)Math.Clamp(ArgLong(args, "timeoutMs") ?? fallback, 0, MaxTimeoutMs);

    private sealed record GameLine(long Id, DateTime Time, string Source, string? Window, string Text);

    private sealed class InvalidParamsException(string message) : Exception(message);

    private static JsonObject TextResult(string text, bool isError = false) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError
    };

    private static JsonObject Ok(JsonNode id, JsonNode result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result
    };

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };
}
