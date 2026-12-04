using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WallpaperSwitcher
{
    /// <summary>
    /// 仅监听 IPv4 loopback 的进程内 HTTP 代理。
    /// HTTPS 使用 CONNECT 隧道，TLS 仍由客户端针对原始域名完成。
    /// </summary>
    public sealed class LocalProxy : IDisposable
    {
        private const int MaxHeaderBytes = 32 * 1024;
        private const int ConnectTimeoutSeconds = 8;
        private const int HappyEyeballsDelayMs = 250;

        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stopSource =
            new CancellationTokenSource();
        private readonly ConcurrentDictionary<TcpClient, byte> _activeClients =
            new ConcurrentDictionary<TcpClient, byte>();
        private readonly string _expectedAuthorization;
        private readonly Task _acceptTask;

        public int Port { get; private set; }
        public WebProxy Proxy { get; private set; }

        private LocalProxy()
        {
            string username = Guid.NewGuid().ToString("N");
            string password = Guid.NewGuid().ToString("N");

            _expectedAuthorization =
                "Basic " +
                Convert.ToBase64String(Encoding.ASCII.GetBytes(username + ":" + password));

            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();

            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

            Proxy = new WebProxy("http://127.0.0.1:" +
                Port.ToString(CultureInfo.InvariantCulture))
            {
                Credentials = new NetworkCredential(username, password),
                BypassProxyOnLocal = false
            };

            _acceptTask = AcceptLoopAsync();
        }
        private static readonly Lazy<LocalProxy> _instance =
            new Lazy<LocalProxy>(() => new LocalProxy());

        public static LocalProxy Instance
        {
            get { return _instance.Value; }
        }
        private async Task AcceptLoopAsync()
        {
            while (!_stopSource.IsCancellationRequested)
            {
                TcpClient client = null;

                try
                {
                    client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    _activeClients.TryAdd(client, 0);

                    // HandleClientAsync 内部捕获请求级异常。
                    Task ignored = HandleClientAsync(client, _stopSource.Token);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (_stopSource.IsCancellationRequested) break;
                    if (client != null) CloseQuietly(client);
                }
                catch
                {
                    if (client != null) CloseQuietly(client);
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken stopToken)
        {
            TcpClient remote = null;

            try
            {
                // Listener 只绑定 127.0.0.1；这里再检查一次对端地址。
                IPEndPoint peer = client.Client.RemoteEndPoint as IPEndPoint;
                if (peer == null || !IPAddress.IsLoopback(peer.Address))
                {
                    await WriteResponseAsync(client.GetStream(),
                        "HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n",
                        stopToken).ConfigureAwait(false);
                    return;
                }

                NetworkStream clientStream = client.GetStream();
                string headerBlock = await ReadHeaderBlockAsync(clientStream, stopToken)
                    .ConfigureAwait(false);

                if (headerBlock == null)
                {
                    return;
                }

                string[] lines = headerBlock.Split(
                    new[] { "\r\n" }, StringSplitOptions.None);

                if (lines.Length == 0)
                {
                    await WriteResponseAsync(clientStream,
                        "HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n",
                        stopToken).ConfigureAwait(false);
                    return;
                }

                string authorization = FindHeader(lines, "Proxy-Authorization");
                if (!String.Equals(
                    authorization,
                    _expectedAuthorization,
                    StringComparison.Ordinal))
                {
                    await WriteResponseAsync(clientStream,
                        "HTTP/1.1 407 Proxy Authentication Required\r\n" +
                        "Proxy-Authenticate: Basic realm=\"LocalHappyEyeballsProxy\"\r\n" +
                        "Connection: close\r\n\r\n",
                        stopToken).ConfigureAwait(false);
                    return;
                }

                string[] requestParts = lines[0].Split(
                    new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

                if (requestParts.Length != 3)
                {
                    await WriteResponseAsync(clientStream,
                        "HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n",
                        stopToken).ConfigureAwait(false);
                    return;
                }

                string method = requestParts[0];
                string target = requestParts[1];
                string version = requestParts[2];

                if (String.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    string host;
                    int port;

                    if (!TryParseAuthority(target, out host, out port))
                    {
                        await WriteResponseAsync(clientStream,
                            "HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n",
                            stopToken).ConfigureAwait(false);
                        return;
                    }

                    remote = await ConnectHappyEyeballsAsync(host, port, stopToken)
                        .ConfigureAwait(false);

                    if (remote == null)
                    {
                        await WriteResponseAsync(clientStream,
                            "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n",
                            stopToken).ConfigureAwait(false);
                        return;
                    }

                    // TLS 握手和证书校验仍由 HttpClient 针对原始域名执行。
                    await WriteResponseAsync(clientStream,
                        "HTTP/1.1 200 Connection Established\r\n\r\n",
                        stopToken).ConfigureAwait(false);

                    await RelayAsync(client, remote, stopToken).ConfigureAwait(false);
                    return;
                }

                // 普通 HTTP 代理请求使用绝对 URI，例如 GET http://example.com/path。
                Uri uri;
                if (!Uri.TryCreate(target, UriKind.Absolute, out uri) ||
                    !String.Equals(uri.Scheme, Uri.UriSchemeHttp,
                        StringComparison.OrdinalIgnoreCase) ||
                    !String.IsNullOrEmpty(uri.UserInfo))
                {
                    await WriteResponseAsync(clientStream,
                        "HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n",
                        stopToken).ConfigureAwait(false);
                    return;
                }

                remote = await ConnectHappyEyeballsAsync(uri.DnsSafeHost, uri.Port, stopToken)
                    .ConfigureAwait(false);

                if (remote == null)
                {
                    await WriteResponseAsync(clientStream,
                        "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n",
                        stopToken).ConfigureAwait(false);
                    return;
                }

                string pathAndQuery = uri.PathAndQuery;
                if (String.IsNullOrEmpty(pathAndQuery))
                {
                    pathAndQuery = "/";
                }

                string rewrittenHeader = RewriteHttpRequestHeader(
                    lines, method, pathAndQuery, version);

                byte[] headerBytes = Encoding.ASCII.GetBytes(rewrittenHeader);
                await remote.GetStream().WriteAsync(
                    headerBytes, 0, headerBytes.Length, stopToken).ConfigureAwait(false);

                // 请求体和响应由两个方向并发透传。
                await RelayAsync(client, remote, stopToken).ConfigureAwait(false);
            }
            catch
            {
                // 每个客户端连接独立处理；单个请求失败不应终止 accept loop。
            }
            finally
            {
                if (remote != null) CloseQuietly(remote);
                CloseQuietly(client);
                byte ignored;
                _activeClients.TryRemove(client, out ignored);
            }
        }

        private static string RewriteHttpRequestHeader(
            string[] lines, string method, string pathAndQuery, string version)
        {
            StringBuilder output = new StringBuilder();
            output.Append(method).Append(' ')
                .Append(pathAndQuery).Append(' ')
                .Append(version).Append("\r\n");

            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (String.IsNullOrEmpty(line)) continue;

                int colon = line.IndexOf(':');
                if (colon <= 0) continue;

                string name = line.Substring(0, colon).Trim();

                // 删除代理专用头以及 hop-by-hop 头；强制上游关闭连接，
                // 使每个代理请求都对应一个简单、可收尾的上游连接。
                if (String.Equals(name, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(name, "Proxy-Connection", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(name, "Proxy-Authenticate", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(name, "Connection", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(name, "Keep-Alive", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(name, "TE", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(name, "Trailer", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(name, "Upgrade", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                output.Append(line).Append("\r\n");
            }

            output.Append("Connection: close\r\n\r\n");
            return output.ToString();
        }

        private static string FindHeader(string[] lines, string name)
        {
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;

                if (String.Equals(lines[i].Substring(0, colon).Trim(),
                    name, StringComparison.OrdinalIgnoreCase))
                {
                    return lines[i].Substring(colon + 1).Trim();
                }
            }

            return null;
        }

        private static async Task<string> ReadHeaderBlockAsync(
            Stream stream, CancellationToken cancellationToken)
        {
            // 逐字节读到 header 结束，避免预读并吞掉紧随其后的请求体。
            using (MemoryStream buffer = new MemoryStream())
            {
                byte[] oneByte = new byte[1];
                int matched = 0;

                while (buffer.Length < MaxHeaderBytes)
                {
                    int read = await stream.ReadAsync(
                        oneByte, 0, 1, cancellationToken).ConfigureAwait(false);

                    if (read == 0) return null;

                    byte value = oneByte[0];
                    buffer.WriteByte(value);

                    if ((matched == 0 && value == '\r') ||
                        (matched == 1 && value == '\n') ||
                        (matched == 2 && value == '\r') ||
                        (matched == 3 && value == '\n'))
                    {
                        matched++;
                        if (matched == 4)
                        {
                            return Encoding.ASCII.GetString(buffer.ToArray());
                        }
                    }
                    else
                    {
                        matched = value == '\r' ? 1 : 0;
                    }
                }

                return null;
            }
        }

        private static bool TryParseAuthority(
            string authority, out string host, out int port)
        {
            host = null;
            port = 0;

            string hostPart;
            string portPart;

            if (authority.StartsWith("[", StringComparison.Ordinal))
            {
                int closeBracket = authority.IndexOf(']');
                if (closeBracket <= 1 ||
                    closeBracket + 1 >= authority.Length ||
                    authority[closeBracket + 1] != ':')
                {
                    return false;
                }

                hostPart = authority.Substring(1, closeBracket - 1);
                portPart = authority.Substring(closeBracket + 2);

                IPAddress parsedIp;
                if (!IPAddress.TryParse(hostPart, out parsedIp) ||
                    parsedIp.AddressFamily != AddressFamily.InterNetworkV6)
                {
                    return false;
                }

                host = parsedIp.ToString();
            }
            else
            {
                int colon = authority.LastIndexOf(':');
                if (colon <= 0 || colon != authority.IndexOf(':'))
                {
                    return false;
                }

                hostPart = authority.Substring(0, colon);
                portPart = authority.Substring(colon + 1);

                if (Uri.CheckHostName(hostPart) == UriHostNameType.Unknown)
                {
                    return false;
                }

                host = hostPart;
            }

            return Int32.TryParse(portPart, NumberStyles.None,
                       CultureInfo.InvariantCulture, out port) &&
                   port > 0 && port <= 65535;
        }

        private static async Task<TcpClient> ConnectHappyEyeballsAsync(
            string host, int port, CancellationToken cancellationToken)
        {
            IPAddress directAddress;
            IPAddress[] addresses;

            if (IPAddress.TryParse(host, out directAddress))
            {
                addresses = new[] { directAddress };
            }
            else
            {
                try
                {
                    addresses = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
                }
                catch
                {
                    return null;
                }
            }

            List<IPAddress> candidates = InterleaveAddresses(addresses);
            if (candidates.Count == 0) return null;

            using (CancellationTokenSource timeoutSource =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (CancellationTokenSource raceSource =
                CancellationTokenSource.CreateLinkedTokenSource(timeoutSource.Token))
            {
                timeoutSource.CancelAfter(TimeSpan.FromSeconds(ConnectTimeoutSeconds));

                List<Task<TcpClient>> pending = new List<Task<TcpClient>>();
                int nextAddress = 0;

                pending.Add(ConnectOneAsync(
                    candidates[nextAddress++], port, raceSource.Token));

                while (pending.Count > 0 || nextAddress < candidates.Count)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (pending.Count == 0)
                    {
                        pending.Add(ConnectOneAsync(
                            candidates[nextAddress++], port, raceSource.Token));
                    }

                    Task delayTask = null;
                    Task completed;

                    if (nextAddress < candidates.Count)
                    {
                        delayTask = Task.Delay(HappyEyeballsDelayMs, raceSource.Token);

                        List<Task> waitTasks = new List<Task>(pending.Count + 1);
                        waitTasks.AddRange(pending);
                        waitTasks.Add(delayTask);

                        completed = await Task.WhenAny(waitTasks).ConfigureAwait(false);
                    }
                    else
                    {
                        completed = await Task.WhenAny(
                            pending.Cast<Task>().ToArray()).ConfigureAwait(false);
                    }

                    if (delayTask != null && completed == delayTask)
                    {
                        if (raceSource.IsCancellationRequested) break;

                        pending.Add(ConnectOneAsync(
                            candidates[nextAddress++], port, raceSource.Token));
                        continue;
                    }

                    Task<TcpClient> connectTask = (Task<TcpClient>)completed;
                    pending.Remove(connectTask);

                    TcpClient connected = await connectTask.ConfigureAwait(false);
                    if (connected != null)
                    {
                        // ConnectOneAsync 的取消注册已在成功返回时释放，
                        // 因此取消其余尝试不会关闭胜出的连接。
                        raceSource.Cancel();
                        return connected;
                    }
                }
            }

            return null;
        }

        private static List<IPAddress> InterleaveAddresses(IPAddress[] addresses)
        {
            List<IPAddress> ipv4 = new List<IPAddress>();
            List<IPAddress> ipv6 = new List<IPAddress>();

            foreach (IPAddress address in addresses)
            {
                if (address.AddressFamily == AddressFamily.InterNetworkV6)
                    ipv6.Add(address);
                else if (address.AddressFamily == AddressFamily.InterNetwork)
                    ipv4.Add(address);
            }

            bool startWithV6 =
                addresses.Length > 0 &&
                addresses[0].AddressFamily == AddressFamily.InterNetworkV6;

            List<IPAddress> result = new List<IPAddress>();
            int i4 = 0;
            int i6 = 0;

            while (i4 < ipv4.Count || i6 < ipv6.Count)
            {
                if (startWithV6)
                {
                    if (i6 < ipv6.Count) result.Add(ipv6[i6++]);
                    if (i4 < ipv4.Count) result.Add(ipv4[i4++]);
                }
                else
                {
                    if (i4 < ipv4.Count) result.Add(ipv4[i4++]);
                    if (i6 < ipv6.Count) result.Add(ipv6[i6++]);
                }
            }

            return result;
        }

        private static async Task<TcpClient> ConnectOneAsync(
            IPAddress address, int port, CancellationToken cancellationToken)
        {
            TcpClient client = new TcpClient(address.AddressFamily);

            using (cancellationToken.Register(delegate
            {
                try { client.Close(); }
                catch { }
            }))
            {
                try
                {
                    await client.ConnectAsync(address, port).ConfigureAwait(false);
                    return client;
                }
                catch
                {
                    CloseQuietly(client);
                    return null;
                }
            }
        }

        private static async Task RelayAsync(
            TcpClient client, TcpClient remote, CancellationToken cancellationToken)
        {
            Task upstream = CopyAsync(
                client.GetStream(), remote.GetStream(), cancellationToken);
            Task downstream = CopyAsync(
                remote.GetStream(), client.GetStream(), cancellationToken);

            // HTTP 上游被要求 Connection: close；CONNECT 则由任一端关闭来收尾。
            await Task.WhenAny(upstream, downstream).ConfigureAwait(false);

            CloseQuietly(client);
            CloseQuietly(remote);

            try { await Task.WhenAll(upstream, downstream).ConfigureAwait(false); }
            catch { }
        }

        private static async Task CopyAsync(
            Stream source, Stream destination, CancellationToken cancellationToken)
        {
            await source.CopyToAsync(
                destination, 81920, cancellationToken).ConfigureAwait(false);
        }

        private static Task WriteResponseAsync(
            Stream stream, string response, CancellationToken cancellationToken)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(response);
            return stream.WriteAsync(bytes, 0, bytes.Length, cancellationToken);
        }

        private static void CloseQuietly(TcpClient client)
        {
            if (client == null) return;
            try { client.Close(); }
            catch { }
        }

        public void Dispose()
        {
            _stopSource.Cancel();

            try { _listener.Stop(); }
            catch { }

            foreach (TcpClient client in _activeClients.Keys)
            {
                CloseQuietly(client);
            }

            _stopSource.Dispose();
        }
    }
}