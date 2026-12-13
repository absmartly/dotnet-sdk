using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using ABSmartly.Extensions;
#if !NETCOREAPP3_0_OR_GREATER
using System.Reflection;
#endif

namespace ABSmartly.Internal;

// Compression of the context GET's response. The SDK advertises the codings it can decode
// (Accept-Encoding) and decodes the body itself, so it works whatever IABsmartlyHttpClient carries
// the request, including one whose handler does no automatic decompression. A handler that does
// decompress removes the coding it decoded from Content-Encoding, so the body is not decoded twice.
// br needs BrotliStream, built into .NET Core 3.0 and later: the netstandard2.0 build looks it up at
// run time and advertises gzip only where it is missing (.NET Framework).
internal static class ContentDecoding
{
    private static readonly Func<Stream, Stream> BrotliDecoder = CreateBrotliDecoder();

    internal static readonly string AcceptEncoding = BrotliDecoder != null ? "gzip, br" : "gzip";

    // The body with every coding of Content-Encoding (applied in the order listed) undone, last
    // first, as a seekable MemoryStream, like the buffered body a deserializer got before. The body
    // is read only asynchronously, as a custom transport's stream may allow nothing else. A body with
    // no coding, or with any coding this SDK cannot decode, is returned unchanged, as before; so is
    // one the platform decoder rejects (it throws), which then reaches the deserializer with the
    // bytes it arrived with. Whatever a decoder accepts, even incomplete input, is passed on as
    // decoded.
    internal static async Task<Stream> DecodeAsync(Stream body, ICollection<string> contentEncoding)
    {
        if (contentEncoding == null || contentEncoding.Count == 0) return body;

        var decoders = new List<Func<Stream, Stream>>();
        foreach (var value in contentEncoding)
        {
            var coding = value.Trim();
            if (coding.Equals("gzip", StringComparison.OrdinalIgnoreCase) ||
                coding.Equals("x-gzip", StringComparison.OrdinalIgnoreCase))
                decoders.Add(stream => new GZipStream(stream, CompressionMode.Decompress, true));
            else if (coding.Equals("br", StringComparison.OrdinalIgnoreCase) && BrotliDecoder != null)
                decoders.Add(BrotliDecoder);
            else if (!coding.Equals("identity", StringComparison.OrdinalIgnoreCase))
                return body;
        }

        if (decoders.Count == 0) return body;

        // A seekable body (an HttpClient that buffered the response) is decoded in place and rewound
        // for the fallback; any other is buffered first.
        var source = body;
        if (!source.CanSeek)
        {
            source = new MemoryStream();
            await body.CopyToAsync(source).ConfigureUnboundContinuation();
            source.Position = 0;
        }

        var start = source.Position;
        var decoderStreams = new List<Stream>();
        try
        {
            var decoding = source;
            for (var i = decoders.Count - 1; i >= 0; i--)
            {
                decoding = decoders[i](decoding);
                decoderStreams.Add(decoding);
            }

            var decoded = new MemoryStream();
            await decoding.CopyToAsync(decoded).ConfigureUnboundContinuation();
            decoded.Position = 0;
            return decoded;
        }
        catch (Exception e) when (e is InvalidDataException || e is InvalidOperationException)
        {
            // GZipStream throws InvalidDataException, BrotliStream InvalidOperationException.
            source.Position = start;
            return source;
        }
        finally
        {
            // Each decoder leaves the stream under it open, so the source can be rewound.
            for (var i = decoderStreams.Count - 1; i >= 0; i--) decoderStreams[i].Dispose();
        }
    }

    private static Func<Stream, Stream> CreateBrotliDecoder()
    {
#if NETCOREAPP3_0_OR_GREATER
        return stream => new BrotliStream(stream, CompressionMode.Decompress, true);
#else
        try
        {
            var type = Type.GetType("System.IO.Compression.BrotliStream, System.IO.Compression.Brotli", false);
            var constructor = type?.GetConstructor(new[] { typeof(Stream), typeof(CompressionMode), typeof(bool) });
            if (constructor == null) return null;
            return stream => (Stream)constructor.Invoke(new object[] { stream, CompressionMode.Decompress, true });
        }
        catch (Exception)
        {
            return null;
        }
#endif
    }
}
