using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace ResMonitor.Monitoring;

public enum FlowOutcome
{
    /// <summary>At least the requested number of bytes arrived.</summary>
    Ok,

    /// <summary>The stream died early: stall, RST, timeout, TLS failure or FIN in the middle of a response.</summary>
    Cut,

    /// <summary>The response finished normally but was smaller than requested: the path is too small, not a block.</summary>
    Short
}

public sealed record FlowOptions(string Sni, string Path, long Bytes, int StallMs, int TimeoutMs);

/// <param name="RawBytes">Bytes read from the socket (TLS records included), not the decrypted body.</param>
/// <param name="Reason">Short cause for Cut ("stall", "reset", "timeout", "tls", "fin", ...).</param>
/// <param name="Seconds">Time from sending the request to the end of the check.</param>
public sealed record FlowResult(FlowOutcome Outcome, long RawBytes, string Reason, double Seconds, int? HttpStatus)
{
    public double BytesPerSecond => Seconds > 0.001 ? RawBytes / Seconds : 0;

    public string Kb => (RawBytes / 1024d).ToString("0", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// "Does a data stream survive?" check against a Reality-style server: a TLS client hello with the donor's
/// SNI is proxied by the server to the real donor site, so a plain HTTPS GET for a big page pulls real data
/// through the same path a VPN connection would use. Nothing is installed on the server, no secrets are sent,
/// and the certificate is deliberately not validated (this measures throughput, not trust).
/// </summary>
public static class FlowCheck
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    public static async Task<FlowResult> RunAsync(IPAddress target, int port, LocalInterface? via, FlowOptions options,
        CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(options.TimeoutMs);

        var total = Stopwatch.StartNew();
        var sinceRequest = new Stopwatch();
        var stage = "connect";
        CountingStream? raw = null;
        var http = new HttpTracker();

        FlowResult Result(FlowOutcome outcome, string reason)
            => new(outcome, raw?.BytesRead ?? 0, reason,
                (sinceRequest.IsRunning ? sinceRequest : total).Elapsed.TotalSeconds, http.Status);

        string Staged(string what) => stage == "http" ? what : $"{stage} {what}";

        try
        {
            using var socket = Probes.CreateTcpSocket(via);
            socket.NoDelay = true;
            await socket.ConnectAsync(new IPEndPoint(target, port), deadline.Token).ConfigureAwait(false);

            stage = "tls";
            raw = new CountingStream(new NetworkStream(socket, ownsSocket: false));
            await using var ssl = new SslStream(raw, leaveInnerStreamOpen: true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = options.Sni,
                ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http11 },
                CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                // Throughput check only: the donor's certificate is irrelevant and nothing secret is sent.
                RemoteCertificateValidationCallback = static (_, _, _, _) => true
            }, deadline.Token).ConfigureAwait(false);

            stage = "http";
            var request = Encoding.ASCII.GetBytes(
                $"GET {options.Path} HTTP/1.1\r\n" +
                $"Host: {options.Sni}\r\n" +
                $"User-Agent: {UserAgent}\r\n" +
                "Accept: text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8\r\n" +
                "Accept-Encoding: identity\r\n" +
                "Connection: close\r\n\r\n");
            sinceRequest.Start();
            await ssl.WriteAsync(request, deadline.Token).ConfigureAwait(false);
            await ssl.FlushAsync(deadline.Token).ConfigureAwait(false);

            var buffer = new byte[16 * 1024];
            while (raw.BytesRead < options.Bytes)
            {
                int read;
                using (var stall = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
                {
                    stall.CancelAfter(options.StallMs);
                    try
                    {
                        read = await ssl.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!deadline.IsCancellationRequested)
                    {
                        return Result(FlowOutcome.Cut, "stall");
                    }
                }

                if (read == 0)
                {
                    // Orderly close. Only a fully delivered response means "the page is just small".
                    return http.CompleteAtEof
                        ? Result(FlowOutcome.Short, "complete")
                        : Result(FlowOutcome.Cut, "fin");
                }

                http.Feed(buffer.AsSpan(0, read));
                if (http.IsComplete && raw.BytesRead < options.Bytes)
                    return Result(FlowOutcome.Short, "complete"); // server keeps the socket open; no need to wait
            }

            return Result(FlowOutcome.Ok, "");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result(FlowOutcome.Cut, Staged("timeout"));
        }
        catch (AuthenticationException)
        {
            return Result(FlowOutcome.Cut, raw?.SawEof == true ? "tls fin" : "tls");
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            var socketError = ex as SocketException ?? ex.InnerException as SocketException;
            var what = socketError?.SocketErrorCode switch
            {
                SocketError.ConnectionReset or SocketError.ConnectionAborted => "reset",
                SocketError.ConnectionRefused => "refused",
                SocketError.TimedOut => "timeout",
                SocketError.HostUnreachable or SocketError.NetworkUnreachable => "unreachable",
                { } code => code.ToString(),
                null => raw?.SawEof == true ? "fin" : "io error"
            };
            return Result(FlowOutcome.Cut, Staged(what));
        }
    }

    /// <summary>Counts raw bytes on the socket, underneath SslStream, so the cut point is reported honestly.</summary>
    private sealed class CountingStream(Stream inner) : Stream
    {
        public long BytesRead { get; private set; }

        /// <summary>The peer closed its side (FIN) at the TCP level.</summary>
        public bool SawEof { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        private int Count(int n)
        {
            if (n == 0) SawEof = true;
            BytesRead += n;
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => Count(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.WriteAsync(buffer, cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.WriteAsync(buffer, offset, count, cancellationToken);

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Just enough HTTP/1.1 framing to tell "the response ended" from "the stream was cut":
    /// Content-Length, chunked terminator, or read-until-close. Redirects are not followed and
    /// the status code does not matter — only the volume does.
    /// </summary>
    private sealed class HttpTracker
    {
        private const int MaxHeader = 64 * 1024;
        private static readonly byte[] HeaderEnd = "\r\n\r\n"u8.ToArray();
        private static readonly byte[] ChunkedEnd = "0\r\n\r\n"u8.ToArray();

        private readonly List<byte> _header = new();
        private readonly byte[] _tail = new byte[ChunkedEnd.Length];
        private int _tailLength;
        private bool _headersDone;
        private long? _contentLength;
        private bool _chunked;
        private long _body;

        public int? Status { get; private set; }

        public bool IsComplete => _headersDone && (NoBody || (_contentLength is { } cl ? _body >= cl : _chunked && TailIsChunkedEnd()));

        /// <summary>At EOF a response without Content-Length / chunked framing is complete by definition.</summary>
        public bool CompleteAtEof => _headersDone && (IsComplete || (_contentLength is null && !_chunked));

        private bool NoBody => Status is 204 or 304 or (>= 100 and < 200);

        public void Feed(ReadOnlySpan<byte> data)
        {
            if (!_headersDone)
            {
                var room = MaxHeader - _header.Count;
                var take = Math.Min(room, data.Length);
                foreach (var b in data[..take]) _header.Add(b);

                var end = IndexOf(_header, HeaderEnd);
                if (end < 0)
                {
                    if (_header.Count >= MaxHeader) _headersDone = true; // garbage: treat the rest as body
                    return;
                }

                ParseHeaders(Encoding.ASCII.GetString(_header.GetRange(0, end).ToArray()));
                _headersDone = true;
                var bodyStart = end + HeaderEnd.Length;
                var already = _header.Count - bodyStart;
                var leftover = new byte[already + (data.Length - take)];
                _header.CopyTo(bodyStart, leftover, 0, already);
                data[take..].CopyTo(leftover.AsSpan(already));
                _header.Clear();
                data = leftover;
            }

            _body += data.Length;
            RememberTail(data);
        }

        private void ParseHeaders(string text)
        {
            var lines = text.Split("\r\n");
            var parts = lines[0].Split(' ', 3);
            if (parts.Length >= 2 && int.TryParse(parts[1], out var code)) Status = code;

            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var name = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && long.TryParse(value, out var cl))
                    _contentLength = cl;
                else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                         && value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                    _chunked = true;
            }

            if (_chunked) _contentLength = null; // RFC 9112: chunked wins
        }

        private void RememberTail(ReadOnlySpan<byte> data)
        {
            foreach (var b in data.Length > _tail.Length ? data[^_tail.Length..] : data)
            {
                if (_tailLength == _tail.Length)
                {
                    Array.Copy(_tail, 1, _tail, 0, _tail.Length - 1);
                    _tailLength--;
                }

                _tail[_tailLength++] = b;
            }
        }

        private bool TailIsChunkedEnd() => _tailLength == _tail.Length && _tail.AsSpan().SequenceEqual(ChunkedEnd);

        private static int IndexOf(List<byte> haystack, byte[] needle)
        {
            for (var i = 0; i + needle.Length <= haystack.Count; i++)
            {
                var match = true;
                for (var j = 0; j < needle.Length && match; j++)
                    match = haystack[i + j] == needle[j];
                if (match) return i;
            }

            return -1;
        }
    }
}
