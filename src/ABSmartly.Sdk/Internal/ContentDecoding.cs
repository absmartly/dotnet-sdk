using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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
    // first, as a seekable MemoryStream, like the buffered body a deserializer got before. A body
    // with no coding, or with any coding this SDK cannot decode, is returned unchanged, as before;
    // so is one that does not decode (corrupt, or already decoded by a handler that kept the
    // header), which then reaches the deserializer as it did before the SDK asked for compression.
    internal static Stream Decode(Stream body, ICollection<string> contentEncoding)
    {
        if (contentEncoding == null || contentEncoding.Count == 0) return body;

        var decoders = new List<Func<Stream, Stream>>();
        foreach (var value in contentEncoding)
        {
            var coding = value.Trim();
            if (coding.Equals("gzip", StringComparison.OrdinalIgnoreCase) ||
                coding.Equals("x-gzip", StringComparison.OrdinalIgnoreCase))
                decoders.Add(stream => new GZipStream(stream, CompressionMode.Decompress));
            else if (coding.Equals("br", StringComparison.OrdinalIgnoreCase) && BrotliDecoder != null)
                decoders.Add(BrotliDecoder);
            else if (!coding.Equals("identity", StringComparison.OrdinalIgnoreCase))
                return body;
        }

        if (decoders.Count == 0) return body;

        var raw = new MemoryStream();
        body.CopyTo(raw);
        try
        {
            Stream decoding = new MemoryStream(raw.GetBuffer(), 0, (int)raw.Length, false);
            for (var i = decoders.Count - 1; i >= 0; i--) decoding = decoders[i](decoding);
            var decoded = new MemoryStream();
            using (decoding) decoding.CopyTo(decoded);
            decoded.Position = 0;
            return decoded;
        }
        catch (Exception e) when (e is InvalidDataException || e is InvalidOperationException)
        {
            // GZipStream throws InvalidDataException, BrotliStream InvalidOperationException.
            raw.Position = 0;
            return raw;
        }
    }

    private static Func<Stream, Stream> CreateBrotliDecoder()
    {
#if NETCOREAPP3_0_OR_GREATER
        return stream => new BrotliStream(stream, CompressionMode.Decompress);
#else
        try
        {
            var type = Type.GetType("System.IO.Compression.BrotliStream, System.IO.Compression.Brotli", false);
            var constructor = type?.GetConstructor(new[] { typeof(Stream), typeof(CompressionMode) });
            if (constructor == null) return null;
            return stream => (Stream)constructor.Invoke(new object[] { stream, CompressionMode.Decompress });
        }
        catch (Exception)
        {
            return null;
        }
#endif
    }
}
