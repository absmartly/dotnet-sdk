using System.Net;
using System.Text;
using ABSmartly.Models;
using Microsoft.Extensions.Logging;

namespace ABSmartly.Sdk.Tests;

[TestFixture]
public class ABSmartlyServiceTests
{
    [SetUp]
    public void SetUp()
    {
        _httpClient = Mock.Of<IABsmartlyHttpClient>();
        _httpClientFactory = Mock.Of<IABsmartlyHttpClientFactory>(x => x.CreateClient() == _httpClient);
        _deserializer = Mock.Of<IContextDataDeserializer>();
        _serializer = Mock.Of<IContextEventSerializer>();
        _loggerFactory = Mock.Of<ILoggerFactory>();
    }

    private IABsmartlyHttpClientFactory _httpClientFactory = null!;
    private IContextDataDeserializer _deserializer = null!;
    private IContextEventSerializer _serializer = null!;
    private ILoggerFactory _loggerFactory = null!;
    private IABsmartlyHttpClient _httpClient = null!;

    [Test]
    public void TestCreateWithInvalidConfiguration()
    {
        Func<ABSmartlyService> act;

        act = () => new ABSmartlyService(null, _httpClientFactory, _deserializer, _serializer, _loggerFactory);
        act.Should().Throw<ArgumentNullException>()
            .WithMessage($"{nameof(ABSmartlyService)} config is required (Parameter 'config')");

        act = () => new ABSmartlyService(H.ServiceConfig("1", "1", "1", "1"), null, _deserializer, _serializer,
            _loggerFactory);
        act.Should().Throw<ArgumentNullException>()
            .WithMessage("HTTP client factory is required (Parameter 'httpClientFactory')");

        act = () => new ABSmartlyService(H.ServiceConfig("1", "1", "1", "1"), _httpClientFactory, null, _serializer,
            _loggerFactory);
        act.Should().Throw<ArgumentNullException>()
            .WithMessage("Data deserializer is required (Parameter 'dataDeserializer')");

        act = () => new ABSmartlyService(H.ServiceConfig("1", "1", "1", "1"), _httpClientFactory, _deserializer, null,
            _loggerFactory);
        act.Should().Throw<ArgumentNullException>()
            .WithMessage("Event serializer is required (Parameter 'eventSerializer')");

        act = () => new ABSmartlyService(H.ServiceConfig(null!, "1", "1", "1"), _httpClientFactory, _deserializer,
            _serializer, _loggerFactory);
        act.Should().Throw<ArgumentNullException>()
            .WithMessage("Missing Application configuration (Parameter 'Application')");

        act = () => new ABSmartlyService(H.ServiceConfig("1", null!, "1", "1"), _httpClientFactory, _deserializer,
            _serializer, _loggerFactory);
        act.Should().Throw<ArgumentNullException>()
            .WithMessage("Missing Endpoint configuration (Parameter 'Endpoint')");

        act = () => new ABSmartlyService(H.ServiceConfig("1", "1", null!, "1"), _httpClientFactory, _deserializer,
            _serializer, _loggerFactory);
        act.Should().Throw<ArgumentNullException>()
            .WithMessage("Missing Environment configuration (Parameter 'Environment')");

        act = () => new ABSmartlyService(H.ServiceConfig("1", "1", "1", null!), _httpClientFactory, _deserializer,
            _serializer, _loggerFactory);
        act.Should().Throw<ArgumentNullException>().WithMessage("Missing APIKey configuration (Parameter 'ApiKey')");
    }

    [Test]
    public void TestCreateWithValidConfiguration()
    {
        Func<ABSmartlyService> act;

        var httpsConfig = H.ServiceConfig("1", "https://test.example.com", "1", "1");

        act = () => new ABSmartlyService(httpsConfig, _httpClientFactory, _deserializer, _serializer);
        act.Should().NotThrow();

        act = () => new ABSmartlyService(httpsConfig, _httpClientFactory, _deserializer, _serializer, null);
        act.Should().NotThrow();

        act = () => new ABSmartlyService(httpsConfig, _httpClientFactory, _deserializer, _serializer, _loggerFactory);
        act.Should().NotThrow();

        var localhostConfig = H.ServiceConfig("1", "http://localhost:8080", "1", "1");
        act = () => new ABSmartlyService(localhostConfig, _httpClientFactory, _deserializer, _serializer);
        act.Should().NotThrow();

        var loopbackConfig = H.ServiceConfig("1", "http://127.0.0.1:8080", "1", "1");
        act = () => new ABSmartlyService(loopbackConfig, _httpClientFactory, _deserializer, _serializer);
        act.Should().NotThrow();

        var ipv6Config = H.ServiceConfig("1", "http://[::1]:3000", "1", "1");
        act = () => new ABSmartlyService(ipv6Config, _httpClientFactory, _deserializer, _serializer);
        act.Should().NotThrow();

        var remoteHttpConfig = H.ServiceConfig("1", "http://test.example.com", "1", "1");
        act = () => new ABSmartlyService(remoteHttpConfig, _httpClientFactory, _deserializer, _serializer);
        act.Should().NotThrow();

        var invalidSchemeConfig = H.ServiceConfig("1", "ftp://test.example.com", "1", "1");
        act = () => new ABSmartlyService(invalidSchemeConfig, _httpClientFactory, _deserializer, _serializer);
        act.Should().Throw<ArgumentException>();
    }

    [Test]
    public async Task TestGetContextData()
    {
        var endpoint = "https://localhost/v1";
        var uri = $"{endpoint}/context?application=website&environment=dev";

        var config = H.ServiceConfig("website", endpoint, "dev", "test-api-key");
        var service = new ABSmartlyService(config, _httpClientFactory, _deserializer, _serializer);

        var bytes = Encoding.UTF8.GetBytes("{}");

        Mock.Get(_httpClient).Setup(x => x.GetAsync(uri))
            .Returns(() => GetResponse(HttpStatusCode.OK, bytes));

        var expected = new ContextData();
        Mock.Get(_deserializer).Setup(x => x.Deserialize(It.IsAny<Stream>()))
            .Returns(() => expected);

        var actual = await service.GetContextDataAsync();

        actual.Should().BeSameAs(expected);
        actual.Should().BeEquivalentTo(expected);

        Mock.Get(_httpClientFactory).Verify(x => x.CreateClient(), Times.Once);
        Mock.Get(_httpClient).Verify(x => x.GetAsync(uri), Times.Once);
        Mock.Get(_deserializer).Verify(x => x.Deserialize(It.IsAny<Stream>()), Times.Once);
        VerifyDefaultHeaders(Mock.Get(_httpClient));
    }

    // Codings stacked in Content-Encoding are undone last first.
    [TestCase("gzip")]
    [TestCase("x-gzip")]
    [TestCase("GZIP")]
    [TestCase("br")]
    [TestCase("BR")]
    [TestCase("br, gzip")]
    [TestCase("identity, gzip")]
    [TestCase("identity")]
    [TestCase(null)]
    public async Task TestGetContextData_DecodesTheContentEncoding(string? contentEncoding)
    {
        var uri = "https://localhost/v1/context?application=website&environment=dev";
        var service = new ABSmartlyService(H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key"),
            _httpClientFactory, new ABSmartly.Services.DefaultContextDataDeserializer(), _serializer);

        var body = Encoding.UTF8.GetBytes("{\"experiments\":[{\"id\":7,\"name\":\"exp_compressed\"}]}");
        var codings = contentEncoding?.Split(',').Select(c => c.Trim()).ToList() ?? new List<string>();
        foreach (var coding in codings) body = Encode(body, coding);
        Mock.Get(_httpClient).Setup(x => x.GetAsync(uri)).Returns(() =>
        {
            var content = new ByteArrayContent(body);
            foreach (var coding in codings) content.Headers.ContentEncoding.Add(coding);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });

        var data = await service.FetchContextDataAsync();

        data.Experiments.Should().ContainSingle().Which.Name.Should().Be("exp_compressed");
        Mock.Get(_httpClient).Verify(x => x.AddHeader("Accept-Encoding",
                It.Is<string>(v => !new[] { "gzip", "br" }.Except(H.AcceptableCodings(v)).Any())),
            Times.Once);
    }

    [TestCase(null)]
    [TestCase("gzip")]
    [TestCase("br")]
    [TestCase("br, gzip")]
    public async Task TestGetContextData_DeserializerGetsASeekableBody(string? contentEncoding)
    {
        var plain = Encoding.UTF8.GetBytes("{\"experiments\":[]}");
        var codings = contentEncoding?.Split(',').Select(c => c.Trim()).ToList() ?? new List<string>();

        (await DeserializedBytes(codings.Aggregate(plain, Encode), codings)).Should().Equal(plain);
    }

    [Test]
    public async Task TestGetContextData_DisposesTheDecodedBody()
    {
        var service = new ABSmartlyService(H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key"),
            _httpClientFactory, _deserializer, _serializer);
        SetupGet(Encode(Encoding.UTF8.GetBytes("{}"), "gzip"), new List<string> { "gzip" });
        Stream? received = null;
        Mock.Get(_deserializer).Setup(x => x.Deserialize(It.IsAny<Stream>())).Callback<Stream>(s => received = s)
            .Returns(new ContextData());

        await service.FetchContextDataAsync();

        received!.CanRead.Should().BeFalse();
    }

    // A custom transport's body may only be readable asynchronously (Read throws).
    [TestCase(null)]
    [TestCase("gzip")]
    [TestCase("br")]
    public async Task TestGetContextData_ReadsAnAsyncOnlyBody(string? coding)
    {
        var plain = Encoding.UTF8.GetBytes("{\"experiments\":[]}");
        var codings = coding == null ? new List<string>() : new List<string> { coding };
        var body = codings.Aggregate(plain, Encode);

        (await DeserializedBytes(body, codings, () => new AsyncOnlyStream(body), seekable: coding != null))
            .Should().Equal(plain);
    }

    // A body the platform decoder rejects (bad gzip CRC, invalid br) reaches the deserializer with the
    // bytes it arrived with, as it did before the SDK asked for compression.
    [TestCase("gzip")]
    [TestCase("br")]
    public async Task TestGetContextData_ARejectedBodyReachesTheDeserializerAsItArrived(string coding)
    {
        byte[] body;
        if (coding == "gzip")
        {
            body = Encode(Encoding.UTF8.GetBytes("{\"experiments\":[]}"), "gzip");
            body[body.Length - 6] ^= 0xff;
        }
        else
        {
            body = new byte[] { 0xff, 0xfe, 0x01, 0x02, 0x03 };
        }

        (await DeserializedBytes(body, new List<string> { coding })).Should().Equal(body);
    }

    // A body that is not compressed although Content-Encoding says so (a transport that decompressed
    // it and kept the header) is rejected by the decoder and so still loads.
    [TestCase("gzip")]
    [TestCase("br")]
    public async Task TestGetContextData_AnAlreadyDecodedBodyLoads(string coding)
    {
        var service = new ABSmartlyService(H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key"),
            _httpClientFactory, new ABSmartly.Services.DefaultContextDataDeserializer(), _serializer);
        SetupGet(Encoding.UTF8.GetBytes("{\"experiments\":[{\"id\":7,\"name\":\"exp_plain\"}]}"),
            new List<string> { coding });

        (await service.FetchContextDataAsync()).Experiments.Should().ContainSingle().Which.Name.Should().Be("exp_plain");
    }

    private async Task<byte[]?> DeserializedBytes(byte[] body, List<string> codings,
        Func<Stream>? stream = null, bool seekable = true)
    {
        var service = new ABSmartlyService(H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key"),
            _httpClientFactory, _deserializer, _serializer);
        SetupGet(body, codings, stream);
        byte[]? read = null;
        Mock.Get(_deserializer).Setup(x => x.Deserialize(It.IsAny<Stream>())).Callback<Stream>(s =>
        {
            if (seekable)
            {
                s.CanSeek.Should().BeTrue();
                s.Position.Should().Be(0);
            }

            using var copy = new MemoryStream();
            s.CopyToAsync(copy).GetAwaiter().GetResult();
            read = copy.ToArray();
        }).Returns(new ContextData());

        await service.FetchContextDataAsync();
        return read;
    }

    private void SetupGet(byte[] body, List<string> codings, Func<Stream>? stream = null, bool direct = false)
    {
        Mock.Get(_httpClient).Setup(x => x.GetAsync("https://localhost/v1/context?application=website&environment=dev"))
            .Returns(() =>
            {
                HttpContent content = stream == null ? new ByteArrayContent(body)
                    : direct ? new DirectStreamContent(stream()) : new StreamContent(stream());
                foreach (var coding in codings) content.Headers.ContentEncoding.Add(coding);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            });
    }

    // A transport body that is seekable but only readable asynchronously, and whose first read can
    // fail: the read failure fails the fetch (it is not taken for a decoder rejection), and a body the
    // decoder rejects is replayed in a form the default, synchronous deserializer can read.
    [TestCase("gzip")]
    [TestCase("br")]
    public async Task TestGetContextData_ASeekableTransportBodyIsBufferedFirst(string coding)
    {
        var json = Encoding.UTF8.GetBytes("{\"experiments\":[{\"id\":7,\"name\":\"exp_plain\"}]}");
        var service = new ABSmartlyService(H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key"),
            _httpClientFactory, new ABSmartly.Services.DefaultContextDataDeserializer(), _serializer);

        SetupGet(json, new List<string> { coding }, () => new AsyncOnlyStream(json, seekable: true, failFirstRead: true));
        await FluentActions.Awaiting(() => service.FetchContextDataAsync()).Should()
            .ThrowAsync<InvalidOperationException>().WithMessage("transport read failed");

        SetupGet(json, new List<string> { coding }, () => new AsyncOnlyStream(json, seekable: true));
        (await service.FetchContextDataAsync()).Experiments.Should().ContainSingle().Which.Name.Should().Be("exp_plain");

        // The same when the content hands the stream over as it is (a MemoryStream subclass).
        SetupGet(json, new List<string> { coding }, () => new AsyncOnlyStream(json, seekable: true, failFirstRead: true),
            direct: true);
        await FluentActions.Awaiting(() => service.FetchContextDataAsync()).Should()
            .ThrowAsync<InvalidOperationException>().WithMessage("transport read failed");
    }

    [Test]
    public async Task TestGetContextData_DisposesTheDecoderChain()
    {
        var service = new ABSmartlyService(H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key"),
            _httpClientFactory, _deserializer, _serializer);
        var body = new[] { "gzip", "br" }.Aggregate(Encoding.UTF8.GetBytes("{}"), Encode);
        var transport = new AsyncOnlyStream(body);
        SetupGet(body, new List<string> { "gzip", "br" }, () => transport, direct: true);
        string? read = null;
        Mock.Get(_deserializer).Setup(x => x.Deserialize(It.IsAny<Stream>()))
            .Callback<Stream>(s => read = new StreamReader(s).ReadToEnd()).Returns(new ContextData());
        var created = new List<Stream>();
        ABSmartly.Internal.ContentDecoding.DecoderCreated = created.Add;
        try
        {
            await service.FetchContextDataAsync();
        }
        finally
        {
            ABSmartly.Internal.ContentDecoding.DecoderCreated = null;
        }

        read.Should().Be("{}");
        // A decoder drops its base stream only when it is disposed itself; CanRead also turns false
        // when only the stream under it was.
        created.Select(d => d switch
        {
            System.IO.Compression.GZipStream gzip => gzip.BaseStream,
            System.IO.Compression.BrotliStream br => br.BaseStream,
            _ => d
        }).Should().HaveCount(2).And.OnlyContain(baseStream => baseStream == null);
    }

    // Content that hands its stream to the reader as it is, as a custom transport's content may.
    private sealed class DirectStreamContent : HttpContent
    {
        private readonly Stream _stream;
        public DirectStreamContent(Stream stream) => _stream = stream;
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult(_stream);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => _stream.CopyToAsync(stream);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _stream.Dispose();
            base.Dispose(disposing);
        }
    }

    // A stream that can only be read asynchronously, as some custom transports return; the framework's
    // CopyToAsync loop reads it through ReadAsync.
    private sealed class AsyncOnlyStream : MemoryStream
    {
        private readonly bool _seekable;
        private bool _failNextRead;

        public AsyncOnlyStream(byte[] bytes, bool seekable = false, bool failFirstRead = false)
        {
            base.Write(bytes, 0, bytes.Length);
            base.Position = 0;
            _seekable = seekable;
            _failNextRead = failFirstRead;
        }

        public override bool CanSeek => _seekable;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(Span<byte> buffer) => throw new NotSupportedException();
        public override int ReadByte() => throw new NotSupportedException();
        public override void CopyTo(Stream destination, int bufferSize) => throw new NotSupportedException();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            FailIfAsked();
            var read = (int)Math.Min(buffer.Length, Length - Position);
            GetBuffer().AsSpan((int)Position, read).CopyTo(buffer.Span);
            Position += read;
            return new(read);
        }

        private void FailIfAsked()
        {
            if (!_failNextRead) return;
            _failNextRead = false;
            throw new InvalidOperationException("transport read failed");
        }
    }

    // A coding the SDK cannot decode (here deflate, which it does not advertise), wherever it is in
    // the list, leaves the body as it was, so the deserializer reports it as before instead of
    // reading a half-decoded body.
    [TestCase("deflate", "gzip")]
    [TestCase("gzip", "deflate")]
    public async Task TestGetContextData_UnknownCodingLeavesTheBodyUnchanged(string first, string second)
    {
        var uri = "https://localhost/v1/context?application=website&environment=dev";
        var service = new ABSmartlyService(H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key"),
            _httpClientFactory, _deserializer, _serializer);
        var body = Encode(Encoding.UTF8.GetBytes("{}"), "gzip");
        Mock.Get(_httpClient).Setup(x => x.GetAsync(uri)).Returns(() =>
        {
            var content = new ByteArrayContent(body);
            content.Headers.ContentEncoding.Add(first);
            content.Headers.ContentEncoding.Add(second);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        byte[]? read = null;
        Mock.Get(_deserializer).Setup(x => x.Deserialize(It.IsAny<Stream>()))
            .Callback<Stream>(s => { using var copy = new MemoryStream(); s.CopyTo(copy); read = copy.ToArray(); })
            .Returns(new ContextData());

        await service.FetchContextDataAsync();

        read.Should().Equal(body);
    }

    [Test]
    public async Task TestPublish_DoesNotAdvertiseCompression()
    {
        var service = new ABSmartlyService(H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key"),
            _httpClientFactory, _deserializer, _serializer);
        Mock.Get(_serializer).Setup(x => x.Serialize(It.IsAny<PublishEvent>())).Returns(Array.Empty<byte>());
        Mock.Get(_httpClient).Setup(x => x.PutAsync(It.IsAny<string>(), It.IsAny<HttpContent>()))
            .Returns(() => GetResponse(HttpStatusCode.OK, Array.Empty<byte>()));

        (await service.PublishAsync(new PublishEvent())).Should().BeTrue();
        Mock.Get(_httpClient).Verify(x => x.AddHeader("Accept-Encoding", It.IsAny<string>()), Times.Never);
    }

    [TestCase("gzip, br", "gzip,br")]
    [TestCase("gzip;q=0, br;q=0", "")]
    [TestCase("GZIP;q=0.5, br;q=0, identity", "gzip,identity")]
    public void AcceptableCodingsDropsRefusedCodings(string acceptEncoding, string expected)
    {
        string.Join(",", H.AcceptableCodings(acceptEncoding)).Should().Be(expected);
    }

    private static byte[] Encode(byte[] body, string coding)
    {
        if (coding == "identity") return body;
        using var output = new MemoryStream();
        using (Stream encoder = coding.ToLowerInvariant() is "gzip" or "x-gzip"
                   ? new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionLevel.Fastest, true)
                   : new System.IO.Compression.BrotliStream(output, System.IO.Compression.CompressionLevel.Fastest, true))
            encoder.Write(body, 0, body.Length);
        return output.ToArray();
    }

    [Test]
    public async Task TestGetContextData_ConnectionError()
    {
        var endpoint = "https://localhost/v1";
        var uri = $"{endpoint}/context?application=website&environment=dev";

        var config = H.ServiceConfig("website", endpoint, "dev", "test-api-key");
        var service = new ABSmartlyService(config, _httpClientFactory, _deserializer, _serializer);

        Mock.Get(_httpClient).Setup(x => x.GetAsync(uri))
            .Throws(new HttpRequestException("connection refused"));

        // As 1.3.0, the public method returns null on a failed fetch.
        (await service.GetContextDataAsync()).Should().BeNull();

        // The SDK's own loading path surfaces the real cause (it becomes ReadyError).
        var act = async () => await service.FetchContextDataAsync();
        await act.Should().ThrowAsync<HttpRequestException>().WithMessage("connection refused");

        Mock.Get(_httpClientFactory).Verify(x => x.CreateClient(), Times.Exactly(2));
        Mock.Get(_httpClient).Verify(x => x.GetAsync(uri), Times.Exactly(2));
        Mock.Get(_deserializer).Verify(x => x.Deserialize(It.IsAny<Stream>()), Times.Never);
    }

    [Test]
    public async Task TestGetContextData_HttpError()
    {
        var endpoint = "https://localhost/v1";
        var uri = $"{endpoint}/context?application=website&environment=dev";

        var config = H.ServiceConfig("website", endpoint, "dev", "test-api-key");
        var service = new ABSmartlyService(config, _httpClientFactory, _deserializer, _serializer);

        Mock.Get(_httpClient).Setup(x => x.GetAsync(uri))
            .Returns(() => GetResponse(HttpStatusCode.BadRequest, Array.Empty<byte>()));

        (await service.GetContextDataAsync()).Should().BeNull("as 1.3.0, a failed fetch returns null");

        var act = async () => await service.FetchContextDataAsync();
        await act.Should().ThrowAsync<HttpRequestException>();

        Mock.Get(_httpClientFactory).Verify(x => x.CreateClient(), Times.Exactly(2));
        Mock.Get(_httpClient).Verify(x => x.GetAsync(uri), Times.Exactly(2));
        Mock.Get(_deserializer).Verify(x => x.Deserialize(It.IsAny<Stream>()), Times.Never);
    }

    [Test]
    public async Task TestGetContextData_DeserializerReturnsNull()
    {
        var endpoint = "https://localhost/v1";
        var uri = $"{endpoint}/context?application=website&environment=dev";

        var config = H.ServiceConfig("website", endpoint, "dev", "test-api-key");
        var service = new ABSmartlyService(config, _httpClientFactory, _deserializer, _serializer);

        Mock.Get(_httpClient).Setup(x => x.GetAsync(uri))
            .Returns(() => GetResponse(HttpStatusCode.OK, Encoding.UTF8.GetBytes("not json")));
        Mock.Get(_deserializer).Setup(x => x.Deserialize(It.IsAny<Stream>()))
            .Returns((ContextData)null!);

        (await service.GetContextDataAsync()).Should().BeNull();

        var act = async () => await service.FetchContextDataAsync();
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*deserializer returned null*");
    }

    [Test]
    public async Task TestGetContextData_MalformedResponseThrowsWithTheDefaultDeserializer()
    {
        // The default deserializer returns null on malformed JSON (as 1.3.0 and Java);
        // the service still fails the fetch, so ReadyError and Refresh see an error.
        var endpoint = "https://localhost/v1";
        var uri = $"{endpoint}/context?application=website&environment=dev";

        var config = H.ServiceConfig("website", endpoint, "dev", "test-api-key");
        var service = new ABSmartlyService(config, _httpClientFactory, new ABSmartly.Services.DefaultContextDataDeserializer(), _serializer);

        Mock.Get(_httpClient).Setup(x => x.GetAsync(uri))
            .Returns(() => GetResponse(HttpStatusCode.OK, Encoding.UTF8.GetBytes("{broken")));

        (await service.GetContextDataAsync()).Should().BeNull();

        var act = async () => await service.FetchContextDataAsync();
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*deserializer returned null*");
    }

    [Test]
    public async Task TestPublish()
    {
        var config = H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key");
        var service = new ABSmartlyService(config, _httpClientFactory, _deserializer, _serializer);

        var publishEvent = new PublishEvent();
        var eventBytes = Array.Empty<byte>();

        Mock.Get(_serializer).Setup(x => x.Serialize(publishEvent)).Returns(eventBytes);
        Mock.Get(_httpClient).Setup(x => x.PutAsync("https://localhost/v1/context", It.IsAny<HttpContent>()))
            .Returns(() => GetResponse(HttpStatusCode.OK, Array.Empty<byte>()));

        var actual = await service.PublishAsync(publishEvent);

        actual.Should().BeTrue();

        Mock.Get(_httpClientFactory).Verify(x => x.CreateClient(), Times.Once);
        Mock.Get(_httpClient).Verify(x =>
            x.PutAsync("https://localhost/v1/context", It.IsAny<HttpContent>()), Times.Once);
        VerifyDefaultHeaders(Mock.Get(_httpClient));
    }

    [Test]
    public async Task TestPublish_ConnectionError()
    {
        var config = H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key");
        var service = new ABSmartlyService(config, _httpClientFactory, _deserializer, _serializer);

        var publishEvent = new PublishEvent();
        var eventBytes = Array.Empty<byte>();

        Mock.Get(_serializer).Setup(x => x.Serialize(publishEvent)).Returns(eventBytes);
        Mock.Get(_httpClient).Setup(x => x.PutAsync("https://localhost/v1/context", It.IsAny<HttpContent>()))
            .Throws<Exception>();

        var actual = await service.PublishAsync(publishEvent);

        actual.Should().BeFalse();

        Mock.Get(_httpClientFactory).Verify(x => x.CreateClient(), Times.Once);
        Mock.Get(_httpClient).Verify(x =>
            x.PutAsync("https://localhost/v1/context", It.IsAny<HttpContent>()), Times.Once);
        VerifyDefaultHeaders(Mock.Get(_httpClient));
    }

    [Test]
    public async Task TestPublish_HttpError()
    {
        var config = H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key");
        var service = new ABSmartlyService(config, _httpClientFactory, _deserializer, _serializer);

        var publishEvent = new PublishEvent();
        var eventBytes = Array.Empty<byte>();

        Mock.Get(_serializer).Setup(x => x.Serialize(publishEvent)).Returns(eventBytes);
        Mock.Get(_httpClient).Setup(x => x.PutAsync("https://localhost/v1/context", It.IsAny<HttpContent>()))
            .Returns(() => GetResponse(HttpStatusCode.BadRequest, Array.Empty<byte>()));

        var actual = await service.PublishAsync(publishEvent);

        actual.Should().BeFalse();

        Mock.Get(_httpClientFactory).Verify(x => x.CreateClient(), Times.Once);
        Mock.Get(_httpClient).Verify(x =>
            x.PutAsync("https://localhost/v1/context", It.IsAny<HttpContent>()), Times.Once);
        VerifyDefaultHeaders(Mock.Get(_httpClient));
    }

    // Every undelivered publish returns false, so DefaultContextPublisher raises it and the context
    // keeps the events, as the Java SDK: any non-2xx status (a final 3xx too: the HTTP client follows
    // redirects, so one that reaches the SDK was not delivered), a transport failure or timeout, and
    // an event the serializer could not write.
    [TestCase(304)]
    [TestCase(307)]
    [TestCase(400)]
    [TestCase(401)]
    [TestCase(404)]
    [TestCase(408)]
    [TestCase(413)]
    [TestCase(422)]
    [TestCase(429)]
    [TestCase(500)]
    [TestCase(503)]
    public async Task AnyNonSuccessStatusIsReportedUndelivered(int status)
    {
        var service = new ABSmartlyService(H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key"),
            _httpClientFactory, _deserializer, _serializer);
        var publishEvent = new PublishEvent();
        Mock.Get(_serializer).Setup(x => x.Serialize(publishEvent)).Returns(Array.Empty<byte>());
        Mock.Get(_httpClient).Setup(x => x.PutAsync("https://localhost/v1/context", It.IsAny<HttpContent>()))
            .Returns(() => GetResponse((HttpStatusCode)status, Array.Empty<byte>()));

        (await service.PublishAsync(publishEvent)).Should().BeFalse();
    }

    // Every 2xx is a delivered publish, as the Java SDK's (code / 100) == 2: none is raised or re-sent.
    [TestCase(200)]
    [TestCase(201)]
    [TestCase(202)]
    [TestCase(204)]
    [TestCase(299)]
    public async Task Any2xxStatusIsReportedDelivered(int status)
    {
        var service = new ABSmartlyService(H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key"),
            _httpClientFactory, _deserializer, _serializer);
        var publishEvent = new PublishEvent();
        Mock.Get(_serializer).Setup(x => x.Serialize(publishEvent)).Returns(Array.Empty<byte>());
        Mock.Get(_httpClient).Setup(x => x.PutAsync("https://localhost/v1/context", It.IsAny<HttpContent>()))
            .Returns(() => GetResponse((HttpStatusCode)status, Array.Empty<byte>()));

        (await service.PublishAsync(publishEvent)).Should().BeTrue();
    }

    [Test]
    public async Task TransportAndSerializerFailuresAreReportedUndelivered()
    {
        var service = new ABSmartlyService(H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key"),
            _httpClientFactory, _deserializer, _serializer);
        var sent = new PublishEvent();
        Mock.Get(_serializer).Setup(x => x.Serialize(sent)).Returns(Array.Empty<byte>());
        Mock.Get(_httpClient).Setup(x => x.PutAsync("https://localhost/v1/context", It.IsAny<HttpContent>()))
            .ThrowsAsync(new HttpRequestException("connection refused"));
        (await service.PublishAsync(sent)).Should().BeFalse();

        var unwritable = new PublishEvent();
        Mock.Get(_serializer).Setup(x => x.Serialize(unwritable)).Throws(new InvalidOperationException("cycle"));
        (await service.PublishAsync(unwritable)).Should().BeFalse();

        var nullBytes = new PublishEvent();
        Mock.Get(_serializer).Setup(x => x.Serialize(nullBytes)).Returns((byte[])null!);
        (await service.PublishAsync(nullBytes)).Should().BeFalse();
    }

    private void VerifyDefaultHeaders(Mock<IABsmartlyHttpClient> httpClientMock)
    {
        httpClientMock.Verify(x => x.AddHeader("X-API-Key", "test-api-key"));
        httpClientMock.Verify(x => x.AddHeader("X-Application", "website"));
        httpClientMock.Verify(x => x.AddHeader("X-Environment", "dev"));
        httpClientMock.Verify(x => x.AddHeader("X-Application-Version", "0"));
        httpClientMock.Verify(x => x.AddHeader("X-Agent", "absmartly-dotnet-sdk/" + PackageVersion()));
    }

    // The <PackageVersion> in the SDK project, which X-Agent must carry.
    private static string PackageVersion()
    {
        var csproj = File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "..", "..", "src", "ABSmartly.Sdk", "ABSmartly.Sdk.csproj"));
        var match = System.Text.RegularExpressions.Regex.Match(csproj, "<PackageVersion>([^<]+)</PackageVersion>");
        match.Success.Should().BeTrue();
        return match.Groups[1].Value;
    }

    // The collector binds X-Application-Version as a Long and rejects anything else with HTTP 400,
    // so only a whole number of 1-18 ASCII digits (after trimming) is sent; anything else is "0",
    // as the Java SDK's Client.applicationVersionHeader().
    [TestCase(null, "0")]
    [TestCase("", "0")]
    [TestCase("   ", "0")]
    [TestCase("1004", "1004")]
    [TestCase(" 1004 ", "1004")]
    [TestCase("3.2.1", "0")]
    [TestCase("-5", "0")]
    [TestCase("+5", "0")]
    [TestCase("1e3", "0")]
    [TestCase("\u0661\u0662", "0")]
    [TestCase("123456789012345678", "123456789012345678")]
    [TestCase("1234567890123456789", "0")]
    public async Task ApplicationVersionHeaderIsAWholeNumberOnGetAndPut(string? configured, string expected)
    {
        var endpoint = "https://localhost/v1";
        var config = H.ServiceConfig("website", endpoint, "dev", "test-api-key");
        config.ApplicationVersion = configured!;
        var service = new ABSmartlyService(config, _httpClientFactory, _deserializer, _serializer);

        var getClient = Mock.Of<IABsmartlyHttpClient>();
        var putClient = Mock.Of<IABsmartlyHttpClient>();
        Mock.Get(_httpClientFactory).SetupSequence(x => x.CreateClient()).Returns(getClient).Returns(putClient);

        Mock.Get(getClient).Setup(x => x.GetAsync($"{endpoint}/context?application=website&environment=dev"))
            .Returns(() => GetResponse(HttpStatusCode.OK, Encoding.UTF8.GetBytes("{}")));
        Mock.Get(_deserializer).Setup(x => x.Deserialize(It.IsAny<Stream>())).Returns(new ContextData());
        (await service.GetContextDataAsync()).Should().NotBeNull();

        var publishEvent = new PublishEvent();
        Mock.Get(_serializer).Setup(x => x.Serialize(publishEvent)).Returns(Array.Empty<byte>());
        Mock.Get(putClient).Setup(x => x.PutAsync($"{endpoint}/context", It.IsAny<HttpContent>()))
            .Returns(() => GetResponse(HttpStatusCode.OK, Array.Empty<byte>()));
        (await service.PublishAsync(publishEvent)).Should().BeTrue();

        foreach (var client in new[] { getClient, putClient })
        {
            Mock.Get(client).Verify(x => x.AddHeader("X-Application-Version", expected), Times.Once);
            Mock.Get(client).Verify(x => x.AddHeader("X-Application-Version", It.Is<string>(v => v != expected)),
                Times.Never);
        }
    }

    [Test]
    public void AgentIsSdkNameSlashVersion()
    {
        ABSmartly.Internal.SdkInfo.Agent.Should().MatchRegex(@"^absmartly-dotnet-sdk/\d+\.\d+\.\d+");
        ABSmartly.Internal.SdkInfo.Version.Should().Be(PackageVersion());
    }

    private Task<HttpResponseMessage> GetResponse(HttpStatusCode statusCode, byte[] bytes)
    {
        return Task.FromResult(new HttpResponseMessage(statusCode)
        {
            Content = new ByteArrayContent(bytes)
        });
    }
}