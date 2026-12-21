using System.IO.Compression;
using System.Text.RegularExpressions;
using HfsSharp.Http;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>
/// Response compression matching koa-compress as configured by HFS's gzipper:
/// threshold 2048 bytes, gzip/deflate only, MIME filter
/// <c>/^text|javascript$|wasm$|xml$|json$|ttf$|otf$/i</c>, and flushing for SSE.
/// </summary>
public static class ResponseCompression
{
    public const int Threshold = 2048;

    private static readonly Regex MimeFilter = new(
        "^text|javascript$|wasm$|xml$|json$|ttf$|otf$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool TypeMatches(string contentType) => MimeFilter.IsMatch(contentType);

    /// <summary>Installs the compression wrapper on the response body. Returns the original stream.</summary>
    public static Stream Install(HttpContext context, HfsRequestState state)
    {
        var original = context.Response.Body;
        context.Response.Body = new CompressionResponseStream(context, state, original);
        return original;
    }

    public enum EncodingChoice
    {
        None,
        Gzip,
        Deflate,
    }

    /// <summary>Parses Accept-Encoding and selects gzip or deflate (identity wins when preferred).</summary>
    public static EncodingChoice SelectEncoding(string? acceptEncoding)
    {
        if (string.IsNullOrWhiteSpace(acceptEncoding))
            return EncodingChoice.None;

        double gzip = -1, deflate = -1, identity = -1, wildcard = -1;
        foreach (var token in acceptEncoding.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = token.Split(';', StringSplitOptions.TrimEntries);
            var name = parts[0].Trim().ToLowerInvariant();
            var q = 1.0;
            for (var i = 1; i < parts.Length; i++)
            {
                var p = parts[i];
                if (p.StartsWith("q=", StringComparison.OrdinalIgnoreCase) && double.TryParse(p.AsSpan(2), System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                    q = parsed;
            }
            switch (name)
            {
                case "gzip":
                case "x-gzip":
                    gzip = Math.Max(gzip, q);
                    break;
                case "deflate":
                    deflate = Math.Max(deflate, q);
                    break;
                case "identity":
                case "br":
                case "zstd":
                    if (name == "identity")
                        identity = Math.Max(identity, q);
                    break;
                case "*":
                    wildcard = Math.Max(wildcard, q);
                    break;
            }
        }

        if (gzip < 0 && wildcard >= 0)
            gzip = wildcard;
        if (deflate < 0 && wildcard >= 0)
            deflate = wildcard;

        // Identity is implicitly acceptable (lowest priority) unless explicitly rejected with q=0.
        var identityQ = identity < 0 ? 0.0001 : identity;
        var best = EncodingChoice.None;
        var bestQ = identityQ;
        if (gzip > 0 && gzip >= bestQ)
        {
            best = EncodingChoice.Gzip;
            bestQ = gzip;
        }
        if (deflate > 0 && deflate > bestQ)
            best = EncodingChoice.Deflate;
        return bestQ <= 0 ? EncodingChoice.None : best;
    }

    internal static bool ShouldCompress(HttpContext context, HfsRequestState state)
    {
        if (state.CompressionDisabled)
            return false;
        var request = context.Request;
        if (HttpMethods.IsHead(request.Method))
            return false;
        var response = context.Response;
        var status = response.StatusCode;
        if (status is 204 or 206 or 304)
            return false;
        if (response.Headers.ContentEncoding.Count > 0 && !string.IsNullOrEmpty(response.Headers.ContentEncoding.ToString()))
            return false;
        if (response.Headers.ContentRange.Count > 0)
            return false;
        var contentType = response.ContentType ?? "";
        if (!state.CompressionBypassMimeFilter && !TypeMatches(contentType))
            return false;
        if (response.ContentLength is { } length && length < Threshold)
            return false;
        return SelectEncoding(request.Headers.AcceptEncoding.ToString()) != EncodingChoice.None;
    }
}

internal sealed class CompressionResponseStream : Stream
{
    private readonly HttpContext _context;
    private readonly HfsRequestState _state;
    private readonly Stream _inner;
    private Stream? _compressor;
    private int _mode; // 0 = undecided, 1 = passthrough, 2 = compressing
    private bool _disposed;

    public CompressionResponseStream(HttpContext context, HfsRequestState state, Stream inner)
    {
        _context = context;
        _state = state;
        _inner = inner;
    }

    private Stream Target => _mode == 2 ? _compressor! : _inner;

    private void EnsureDecision()
    {
        if (_mode != 0)
            return;
        var choice = ResponseCompression.ShouldCompress(_context, _state)
            ? ResponseCompression.SelectEncoding(_context.Request.Headers.AcceptEncoding.ToString())
            : ResponseCompression.EncodingChoice.None;

        if (choice == ResponseCompression.EncodingChoice.None)
        {
            _mode = 1;
            return;
        }

        var response = _context.Response;
        response.Headers.ContentLength = null;
        response.Headers.Remove("Content-Length");
        response.Headers.ContentEncoding = choice == ResponseCompression.EncodingChoice.Gzip ? "gzip" : "deflate";
        var vary = response.Headers.Vary.ToString();
        if (!vary.Contains("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
            response.Headers.Vary = string.IsNullOrEmpty(vary) ? "Accept-Encoding" : vary + ", Accept-Encoding";

        _compressor = choice == ResponseCompression.EncodingChoice.Gzip
            ? new GZipStream(_inner, CompressionLevel.Optimal, leaveOpen: true)
            : new DeflateStream(_inner, CompressionLevel.Optimal, leaveOpen: true);
        _mode = 2;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
        if (_mode == 2)
        {
            _compressor!.Flush();
            return;
        }
        if (_mode == 1)
            _inner.Flush();
    }

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (_mode == 2)
        {
            await _compressor!.FlushAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        if (_mode == 1)
            await _inner.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (count == 0)
            return;
        EnsureDecision();
        Target.Write(buffer, offset, count);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0)
            return;
        EnsureDecision();
        if (_mode == 2)
            await _compressor!.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        else
            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            Finish();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await FinishAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    private void Finish()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_compressor is not null)
        {
            try { _compressor.Dispose(); } catch { }
            _compressor = null;
        }
    }

    private async ValueTask FinishAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_compressor is not null)
        {
            try { await _compressor.DisposeAsync().ConfigureAwait(false); } catch { }
            _compressor = null;
        }
    }
}
