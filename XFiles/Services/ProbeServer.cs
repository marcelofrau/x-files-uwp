using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace XFiles.Services
{
    public sealed class ProbeControlResult
    {
        public bool Ok { get; set; }
        public int HttpStatus { get; set; } = 200;
        public string Message { get; set; } = "";
    }

    public sealed class ProbeServerConfig
    {
        public int Port { get; set; } = ProbeHelpers.DefaultPort;
        public string LogFilePath { get; set; }
        public Func<Task<string>> GetStatusJsonAsync { get; set; }
        public Func<Task<string>> GetEntriesJsonAsync { get; set; }
        public Func<Task<byte[]>> CaptureScreenshotPngAsync { get; set; }
        public Func<string, string, Task<ProbeControlResult>> OnControlAsync { get; set; }
    }

    /// <summary>
    /// Lightweight local-LAN HTTP/1.1 diagnostic probe and control harness (TCP port 8765),
    /// matching the X-Amp / Gopher64 Xbox UWP probe convention. Runs on a background thread
    /// so /logs and basic health remain reachable even if the XAML UI thread stalls.
    /// </summary>
    public sealed class ProbeServer : IDisposable
    {
        private readonly ProbeServerConfig _config;
        private TcpListener _listener;
        private CancellationTokenSource _cts;
        private Task _acceptLoop;

        public int BoundPort { get; private set; }
        public bool IsRunning => _listener != null && _cts != null && !_cts.IsCancellationRequested;

        public ProbeServer(ProbeServerConfig config)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
        }

        public bool Start()
        {
            if (IsRunning) return true;
            try
            {
                _cts = new CancellationTokenSource();
                _listener = new TcpListener(IPAddress.Any, _config.Port);
                _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _listener.Start(8);
                BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
                Log.Info("ProbeServer: listening on tcp/{Port}", BoundPort);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn("ProbeServer: failed to bind port {Port}: {Error}", _config.Port, ex.Message);
                Stop();
                return false;
            }
        }

        public void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            _listener = null;
            try { _cts?.Dispose(); } catch { }
            _cts = null;
            BoundPort = 0;
        }

        public void Dispose() => Stop();

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = null;
                try
                {
                    client = await _listener.AcceptTcpClientAsync();
                }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                        Log.Verb("ProbeServer: accept error: {Error}", ex.Message);
                    continue;
                }

                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 3000;
                    client.SendTimeout = 5000;
                    using (var stream = client.GetStream())
                    {
                        var buf = new byte[4096];
                        int read = await ReadHeadersAsync(stream, buf);
                        if (read <= 0) return;

                        string raw = Encoding.ASCII.GetString(buf, 0, read);
                        int lineEnd = raw.IndexOf("\r\n", StringComparison.Ordinal);
                        if (lineEnd < 0) lineEnd = raw.IndexOf('\n');
                        string requestLine = lineEnd > 0 ? raw.Substring(0, lineEnd) : raw;
                        string[] parts = requestLine.Split(' ');
                        if (parts.Length < 2)
                        {
                            await SendJsonAsync(stream, 400, "Bad Request", "{\"error\":\"malformed request\"}");
                            return;
                        }

                        string method = parts[0];
                        ProbeHelpers.SplitHttpTarget(parts[1], out string path, out string query);

                        if (path == "/" || path == "/status")
                        {
                            string body = _config.GetStatusJsonAsync != null
                                ? await _config.GetStatusJsonAsync()
                                : "{}";
                            await SendJsonAsync(stream, 200, "OK", body);
                        }
                        else if (path == "/entries")
                        {
                            string body = _config.GetEntriesJsonAsync != null
                                ? await _config.GetEntriesJsonAsync()
                                : "[]";
                            await SendJsonAsync(stream, 200, "OK", body);
                        }
                        else if (path == "/logs")
                        {
                            await HandleLogsAsync(stream, query);
                        }
                        else if (path == "/screenshot")
                        {
                            byte[] png = _config.CaptureScreenshotPngAsync != null
                                ? await _config.CaptureScreenshotPngAsync()
                                : null;
                            if (png == null || png.Length == 0)
                            {
                                await SendJsonAsync(stream, 503, "Service Unavailable", "{\"error\":\"screenshot unavailable\"}");
                                return;
                            }
                            await SendBytesAsync(stream, 200, "OK", "image/png", png);
                        }
                        else if (path == "/key" || path == "/input" || path == "/select" || path == "/action")
                        {
                            if (!ProbeHelpers.IsControlAuthorized(method, raw))
                            {
                                await SendJsonAsync(stream, 403, "Forbidden",
                                    "{\"error\":\"control routes require POST and X-XFiles-Control: 1\"}");
                                return;
                            }
                            if (_config.OnControlAsync == null)
                            {
                                await SendJsonAsync(stream, 503, "Service Unavailable",
                                    "{\"error\":\"control handler unavailable\"}");
                                return;
                            }

                            var res = await _config.OnControlAsync(path, query);
                            if (res != null && res.Ok)
                            {
                                string st = _config.GetStatusJsonAsync != null
                                    ? await _config.GetStatusJsonAsync()
                                    : "{}";
                                string json = $"{{\"ok\":true,\"message\":\"{ProbeHelpers.JsonEscape(res.Message)}\",\"status\":{st}}}";
                                await SendJsonAsync(stream, 200, "OK", json);
                            }
                            else
                            {
                                int code = res?.HttpStatus ?? 400;
                                string text = code == 409 ? "Conflict" : (code == 503 ? "Service Unavailable" : "Bad Request");
                                string msg = ProbeHelpers.JsonEscape(res?.Message ?? "action rejected");
                                await SendJsonAsync(stream, code, text, $"{{\"ok\":false,\"error\":\"{msg}\"}}");
                            }
                        }
                        else
                        {
                            await SendJsonAsync(stream, 404, "Not Found",
                                "{\"error\":\"unknown route\",\"routes\":[\"/status\",\"/entries\",\"/logs\",\"/screenshot\",\"/key\",\"/input\",\"/select\",\"/action\"]}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Verb("ProbeServer: client error: {Error}", ex.Message);
                }
            }
        }

        private static async Task<int> ReadHeadersAsync(NetworkStream stream, byte[] buf)
        {
            int total = 0;
            while (total < buf.Length)
            {
                int n = await stream.ReadAsync(buf, total, buf.Length - total);
                if (n <= 0) break;
                total += n;
                if (total >= 4)
                {
                    for (int i = Math.Max(0, total - n - 3); i <= total - 4; i++)
                    {
                        if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                            return total;
                    }
                }
            }
            return total;
        }

        private async Task HandleLogsAsync(NetworkStream stream, string query)
        {
            string logPath = _config.LogFilePath;
            if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath))
            {
                await SendTextAsync(stream, 404, "Not Found", "log file not found\n");
                return;
            }

            const int MaxBytes = 512 * 1024;
            long totalLen;
            string output;

            using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                totalLen = fs.Length;
                string sinceStr = ProbeHelpers.QueryParam(query, "since");
                string tailStr = ProbeHelpers.QueryParam(query, "tail");

                if (!string.IsNullOrEmpty(sinceStr) && long.TryParse(sinceStr, out long since))
                {
                    if (since < 0) since = 0;
                    if (since >= totalLen)
                    {
                        output = "";
                    }
                    else
                    {
                        int toRead = (int)Math.Min(totalLen - since, MaxBytes);
                        fs.Seek(since, SeekOrigin.Begin);
                        var bytes = new byte[toRead];
                        int got = fs.Read(bytes, 0, toRead);
                        output = Encoding.UTF8.GetString(bytes, 0, got);
                    }
                }
                else
                {
                    int tailLines = 200;
                    if (!string.IsNullOrEmpty(tailStr) && int.TryParse(tailStr, out int parsed))
                        tailLines = Math.Max(1, Math.Min(5000, parsed));

                    long readFrom = Math.Max(0, totalLen - MaxBytes);
                    int toRead = (int)(totalLen - readFrom);
                    fs.Seek(readFrom, SeekOrigin.Begin);
                    var bytes = new byte[toRead];
                    int got = fs.Read(bytes, 0, toRead);
                    output = ProbeHelpers.TailLines(Encoding.UTF8.GetString(bytes, 0, got), tailLines);
                }
            }

            await SendBytesAsync(
                stream, 200, "OK", "text/plain; charset=utf-8",
                Encoding.UTF8.GetBytes(output),
                $"X-Log-Size: {totalLen}\r\n");
        }

        private static Task SendJsonAsync(NetworkStream stream, int code, string status, string json) =>
            SendBytesAsync(stream, code, status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json ?? "{}"));

        private static Task SendTextAsync(NetworkStream stream, int code, string status, string text) =>
            SendBytesAsync(stream, code, status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text ?? ""));

        private static async Task SendBytesAsync(
            NetworkStream stream, int code, string status, string contentType, byte[] body, string extraHeaders = "")
        {
            byte[] payload = body ?? Array.Empty<byte>();
            string header =
                $"HTTP/1.1 {code} {status}\r\n" +
                $"Content-Type: {contentType}\r\n" +
                $"Content-Length: {payload.Length}\r\n" +
                $"Access-Control-Allow-Origin: *\r\n" +
                $"Connection: close\r\n" +
                extraHeaders + "\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            await stream.WriteAsync(headerBytes, 0, headerBytes.Length);
            if (payload.Length > 0)
                await stream.WriteAsync(payload, 0, payload.Length);
            await stream.FlushAsync();
        }
    }
}
