using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;

namespace ManagedProbe;

internal static class IosHttpHelper
{
    private const string ProbeHost = "api.steampowered.com";
    private const int ProbePort = 443;
    private const string ProbeUrl = "https://api.steampowered.com/ISteamDirectory/GetCMListForConnect/v1/?cellid=0";

    private static readonly SemaphoreSlim s_probeSem = new(1, 1);
    private static volatile bool s_probeSucceeded;
    private static volatile SslProtocols s_preferredSslProtocols = SslProtocols.None;
    private static volatile bool s_useSyncConnect;

    public static HttpClient CreateHttpClient(
        bool allowDecompression,
        TimeSpan? connectTimeout = null,
        TimeSpan? totalTimeout = null,
        string? userAgentProduct = null,
        string? userAgentVersion = null)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = allowDecompression ? DecompressionMethods.All : DecompressionMethods.None,
            ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = s_preferredSslProtocols,
            },
            ConnectCallback = ConnectWithIpv4FirstAsync,
        };

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = totalTimeout ?? TimeSpan.FromSeconds(30),
        };

        if (!string.IsNullOrWhiteSpace(userAgentProduct) && !string.IsNullOrWhiteSpace(userAgentVersion))
        {
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(userAgentProduct, userAgentVersion));
        }

        return client;
    }

    private static async ValueTask<Stream> ConnectWithIpv4FirstAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        string host = context.DnsEndPoint.Host;
        int port = context.DnsEndPoint.Port;

        IPAddress[] raw = IPAddress.TryParse(host, out IPAddress? literal)
            ? new[] { literal }
            : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);

        if (raw.Length == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        IPAddress[] ordered = raw
            .OrderBy(ip => ip.AddressFamily == AddressFamily.InterNetwork ? 0 : ip.AddressFamily == AddressFamily.InterNetworkV6 ? 1 : 2)
            .ToArray();

        Exception? lastEx = null;
        Exception? firstIpv4Error = null;
        foreach (IPAddress ip in ordered)
        {
            ct.ThrowIfCancellationRequested();

            using var perIpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            perIpCts.CancelAfter(TimeSpan.FromSeconds(3));

            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
            };

            try
            {
                if (s_useSyncConnect)
                {
                    await ConnectSyncAsync(socket, ip, port, perIpCts.Token).ConfigureAwait(false);
                }
                else
                {
                    await socket.ConnectAsync(ip, port, perIpCts.Token).ConfigureAwait(false);
                }

                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try { socket.Dispose(); } catch { }
                throw;
            }
            catch (Exception ex)
            {
                try { socket.Dispose(); } catch { }
                Exception err = ex is OperationCanceledException
                    ? new TimeoutException($"TCP connect to {ip}:{port} timed out after 3s.", ex)
                    : ex;

                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    firstIpv4Error ??= err;
                    lastEx = err;
                }
                else if (err is SocketException { SocketErrorCode: SocketError.HostUnreachable or SocketError.NetworkUnreachable } &&
                         firstIpv4Error != null)
                {
                    lastEx = firstIpv4Error;
                }
                else
                {
                    lastEx = err;
                }
            }
        }

        if (lastEx != null)
        {
            ExceptionDispatchInfo.Capture(lastEx).Throw();
        }

        throw new SocketException((int)SocketError.HostNotFound);
    }

    private static async Task ConnectSyncAsync(Socket socket, IPAddress ip, int port, CancellationToken ct)
    {
        using CancellationTokenRegistration reg = ct.Register(() =>
        {
            try { socket.Dispose(); } catch { }
        });

        await Task.Run(() => socket.Connect(ip, port), ct).WaitAsync(ct).ConfigureAwait(false);
    }

    public static async Task RunNetworkProbeOnceAsync(Action<string> log, CancellationToken ct)
    {
        if (s_probeSucceeded)
        {
            return;
        }

        await s_probeSem.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (s_probeSucceeded)
            {
                return;
            }

            // Stage 1: DNS resolution
            IPAddress[] orderedIps;
            var sw = Stopwatch.StartNew();
            try
            {
                using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                dnsCts.CancelAfter(TimeSpan.FromSeconds(4));

                IPAddress[] addrs = await Dns.GetHostAddressesAsync(ProbeHost, dnsCts.Token).ConfigureAwait(false);
                if (addrs.Length == 0)
                {
                    log($"[NET] DNS {ProbeHost} -> empty address list in {sw.ElapsedMilliseconds} ms");
                    RunNativeHttpsProbe(log);
                    return;
                }

                orderedIps = addrs
                    .OrderBy(ip => ip.AddressFamily == AddressFamily.InterNetwork ? 0 : ip.AddressFamily == AddressFamily.InterNetworkV6 ? 1 : 2)
                    .ToArray();

                log($"[NET] DNS {ProbeHost} -> {string.Join(", ", orderedIps.Select(a => a.ToString()))} in {sw.ElapsedMilliseconds} ms");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                log($"[NET] DNS {ProbeHost} -> FAIL ({FormatExceptionChain(ex)}) in {sw.ElapsedMilliseconds} ms");
                RunNativeHttpsProbe(log);
                return;
            }

            IPAddress targetIp = orderedIps[0];

            // Stage 2: TCP connect (async first, then sync fallback if async hangs or fails)
            Socket? probeSocket = await ConnectProbeSocketWithFallbackAsync(targetIp, ProbePort, log, ct).ConfigureAwait(false);
            if (probeSocket == null)
            {
                RunNativeHttpsProbe(log);
                return;
            }

            // Stage 3: TLS handshake (Network.framework default vs SecureTransport TLS 1.2 fallback)
            try
            {
                await ProbeTlsWithFallbackAsync(probeSocket, targetIp, ProbeHost, ProbePort, log, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                log($"[NET] TLS probe unexpected error: {FormatExceptionChain(ex)}");
            }

            // Stage 4: Full HttpClient GET against SteamDirectory
            sw.Restart();
            try
            {
                using var httpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                httpCts.CancelAfter(TimeSpan.FromSeconds(8));

                using HttpClient http = CreateHttpClient(
                    allowDecompression: true,
                    connectTimeout: TimeSpan.FromSeconds(6),
                    totalTimeout: TimeSpan.FromSeconds(8),
                    userAgentProduct: "tModLoader-iOS-Probe",
                    userAgentVersion: "0.3"
                );
                using HttpResponseMessage resp = await http.GetAsync(ProbeUrl, httpCts.Token).ConfigureAwait(false);
                byte[] body = await resp.Content.ReadAsByteArrayAsync(httpCts.Token).ConfigureAwait(false);
                log($"[NET] HTTP SteamDirectory -> {(int)resp.StatusCode} ({body.Length} bytes) in {sw.ElapsedMilliseconds} ms");

                if (resp.IsSuccessStatusCode)
                {
                    s_probeSucceeded = true;
                    return;
                }

                RunNativeHttpsProbe(log);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                log($"[NET] HTTP SteamDirectory -> FAIL in {sw.ElapsedMilliseconds} ms: {ex}");
                RunNativeHttpsProbe(log);
            }
        }
        finally
        {
            s_probeSem.Release();
        }
    }

    private static async Task<Socket?> ConnectProbeSocketWithFallbackAsync(
        IPAddress targetIp,
        int port,
        Action<string> log,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        Socket? asyncSocket = new Socket(targetIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };

        try
        {
            using var asyncCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            asyncCts.CancelAfter(TimeSpan.FromSeconds(4));

            await asyncSocket.ConnectAsync(targetIp, port, asyncCts.Token).ConfigureAwait(false);
            log($"[NET] TCP async {targetIp}:{port} -> OK in {sw.ElapsedMilliseconds} ms");
            Socket result = asyncSocket;
            asyncSocket = null;
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log($"[NET] TCP async {targetIp}:{port} -> FAIL ({FormatExceptionChain(ex)}) in {sw.ElapsedMilliseconds} ms");
        }
        finally
        {
            if (asyncSocket != null)
            {
                try { asyncSocket.Dispose(); } catch { }
            }
        }

        sw.Restart();
        Socket? syncSocket = new Socket(targetIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };

        try
        {
            using var syncCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            syncCts.CancelAfter(TimeSpan.FromSeconds(4));

            await ConnectSyncAsync(syncSocket, targetIp, port, syncCts.Token).ConfigureAwait(false);
            s_useSyncConnect = true;
            log($"[NET] TCP sync {targetIp}:{port} -> OK in {sw.ElapsedMilliseconds} ms");
            log("[NET] Auto-enabled sync TCP connect fallback.");
            Socket result = syncSocket;
            syncSocket = null;
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log($"[NET] TCP sync {targetIp}:{port} -> FAIL ({FormatExceptionChain(ex)}) in {sw.ElapsedMilliseconds} ms");
            return null;
        }
        finally
        {
            if (syncSocket != null)
            {
                try { syncSocket.Dispose(); } catch { }
            }
        }
    }

    private static async Task ProbeTlsWithFallbackAsync(
        Socket probeSocket,
        IPAddress targetIp,
        string targetHost,
        int port,
        Action<string> log,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        bool nwOk = false;

        try
        {
            await using var netStream = new NetworkStream(probeSocket, ownsSocket: true);
            await using var ssl = new SslStream(netStream, leaveInnerStreamOpen: false);

            using var tlsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tlsCts.CancelAfter(TimeSpan.FromSeconds(5));

            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
                EnabledSslProtocols = SslProtocols.None,
            }, tlsCts.Token).ConfigureAwait(false);

            s_preferredSslProtocols = SslProtocols.None;
            nwOk = true;
            log($"[NET] TLS (Network.framework) -> OK ({ssl.SslProtocol}, {ssl.NegotiatedCipherSuite}) in {sw.ElapsedMilliseconds} ms");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log($"[NET] TLS (Network.framework) -> FAIL ({FormatExceptionChain(ex)}) in {sw.ElapsedMilliseconds} ms");
        }

        if (nwOk)
        {
            return;
        }

        // Open a fresh TCP socket and test legacy SecureTransport (forced via SslProtocols.Tls12).
        Socket? fallbackSocket = new Socket(targetIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };

        try
        {
            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connCts.CancelAfter(TimeSpan.FromSeconds(4));

            if (s_useSyncConnect)
            {
                await ConnectSyncAsync(fallbackSocket, targetIp, port, connCts.Token).ConfigureAwait(false);
            }
            else
            {
                await fallbackSocket.ConnectAsync(targetIp, port, connCts.Token).ConfigureAwait(false);
            }

            Socket ownedSocket = fallbackSocket;
            fallbackSocket = null;

            sw.Restart();
            await using var netStream2 = new NetworkStream(ownedSocket, ownsSocket: true);
            await using var ssl2 = new SslStream(netStream2, leaveInnerStreamOpen: false);

            using var tls2Cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tls2Cts.CancelAfter(TimeSpan.FromSeconds(5));

            await ssl2.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
                EnabledSslProtocols = SslProtocols.Tls12,
            }, tls2Cts.Token).ConfigureAwait(false);

            s_preferredSslProtocols = SslProtocols.Tls12;
            log($"[NET] TLS (SecureTransport TLS 1.2) -> OK ({ssl2.SslProtocol}, {ssl2.NegotiatedCipherSuite}) in {sw.ElapsedMilliseconds} ms");
            log("[NET] Auto-selected SecureTransport (TLS 1.2) fallback.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log($"[NET] TLS (SecureTransport TLS 1.2) -> FAIL ({FormatExceptionChain(ex)}) in {sw.ElapsedMilliseconds} ms");
        }
        finally
        {
            if (fallbackSocket != null)
            {
                try { fallbackSocket.Dispose(); } catch { }
            }
        }
    }

    private static unsafe void RunNativeHttpsProbe(Action<string> log)
    {
        try
        {
            IntPtr main = NativeLibrary.GetMainProgramHandle();
            if (!NativeLibrary.TryGetExport(main, "tml_probe_https", out IntPtr fnPtr) || fnPtr == IntPtr.Zero)
            {
                log("[NET] Native NSURLSession -> unavailable (tml_probe_https not exported)");
                return;
            }

            var probeFn = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int, int>)fnPtr;
            IntPtr urlPtr = Marshal.StringToCoTaskMemUTF8(ProbeUrl);
            byte[] buf = new byte[512];
            try
            {
                int rc;
                fixed (byte* pBuf = buf)
                {
                    rc = probeFn(urlPtr, (IntPtr)pBuf, buf.Length);
                }

                int nul = Array.IndexOf(buf, (byte)0);
                int len = nul >= 0 ? nul : buf.Length;
                string msg = Encoding.UTF8.GetString(buf, 0, len);
                log($"[NET] Native NSURLSession -> rc={rc}: {msg}");
            }
            finally
            {
                Marshal.ZeroFreeCoTaskMemUTF8(urlPtr);
            }
        }
        catch (Exception ex)
        {
            log($"[NET] Native NSURLSession -> error: {FormatExceptionChain(ex)}");
        }
    }

    private static string FormatExceptionChain(Exception ex)
    {
        var sb = new StringBuilder();
        Exception? cur = ex;
        int depth = 0;
        while (cur != null && depth < 4)
        {
            if (depth > 0)
            {
                sb.Append(" <- ");
            }
            sb.Append(cur.GetType().Name).Append(": ").Append(cur.Message);
            cur = cur.InnerException;
            depth++;
        }
        return sb.ToString();
    }

    public static async Task<long> ProbeTcpLatencyMsAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host) || port <= 0)
        {
            return -1;
        }

        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(timeout);

        try
        {
            IPAddress[] raw = IPAddress.TryParse(host, out IPAddress? literal)
                ? new[] { literal }
                : await Dns.GetHostAddressesAsync(host, probeCts.Token).ConfigureAwait(false);

            if (raw.Length == 0)
            {
                return -1;
            }

            IPAddress[] ordered = raw
                .OrderBy(ip => ip.AddressFamily == AddressFamily.InterNetwork ? 0 : ip.AddressFamily == AddressFamily.InterNetworkV6 ? 1 : 2)
                .ToArray();

            var sw = Stopwatch.StartNew();
            foreach (IPAddress ip in ordered)
            {
                probeCts.Token.ThrowIfCancellationRequested();

                var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true,
                };
                try
                {
                    if (s_useSyncConnect)
                    {
                        await ConnectSyncAsync(socket, ip, port, probeCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await socket.ConnectAsync(ip, port, probeCts.Token).ConfigureAwait(false);
                    }
                    return sw.ElapsedMilliseconds;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Try next resolved IP before probe timeout expires.
                }
                finally
                {
                    try { socket.Dispose(); } catch { }
                }
            }

            return -1;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return -1;
        }
    }
}
