using System.Text;
using AlteredOwnership.Server.Endpoints;
using AlteredOwnership.Server.Infrastructure.Hosting;

namespace AlteredOwnership.Server.Tests.Infrastructure;

public class NullByteAndZipCapTests
{
    [Fact]
    public async Task ReadBoundedAsync_returns_bytes_at_exact_limit_and_null_when_exceeded()
    {
        using var exact = new NonSeekableStream(new byte[1024]);
        var exactResult = await CollectionEndpoints.ReadBoundedAsync(exact, 1024, CancellationToken.None);
        Assert.NotNull(exactResult);
        Assert.Equal(1024, exactResult.Length);

        using var overByOne = new NonSeekableStream(new byte[1025]);
        var overResult = await CollectionEndpoints.ReadBoundedAsync(overByOne, 1024, CancellationToken.None);
        Assert.Null(overResult);
    }

    [Theory]
    [InlineData("application/json", true)]
    [InlineData("application/json; charset=utf-8", true)]
    [InlineData("application/problem+json", true)]
    [InlineData("multipart/form-data; boundary=abc", false)]
    [InlineData("application/octet-stream", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void IsJsonContentType_skips_multipart_and_binary_uploads(string? contentType, bool expected)
    {
        Assert.Equal(expected, NullByteRejectionMiddleware.IsJsonContentType(contentType));
    }

    [Theory]
    [InlineData("""{"a":"hello\u0000world"}""", true)]
    [InlineData("""{"bad\u0000key":"ok"}""", true)]
    [InlineData("""{"a":"literal \\u0000 text"}""", false)]
    [InlineData("""{"a":"normal string"}""", false)]
    [InlineData("""{"a":"half a pair \ud800"}""", true)]
    [InlineData("""{"\udc00":"half a pair in a key"}""", true)]
    [InlineData("""{"a":"\ud83c\udccf"}""", false)]
    [InlineData("{malformed json", false)]
    public void ContainsInvalidText_detects_nulls_and_lone_surrogates_without_false_positives(string json, bool expected)
    {
        Assert.Equal(expected, NullByteRejectionMiddleware.ContainsInvalidText(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void ContainsInvalidText_detects_raw_zero_byte_and_broken_utf8()
    {
        Assert.True(NullByteRejectionMiddleware.ContainsInvalidText(Encoding.UTF8.GetBytes("{\"a\":\"x\0y\"}")));
        Assert.True(NullByteRejectionMiddleware.ContainsInvalidText([.. "{\"a\":\""u8, 0xFF, 0xFE, .. "\"}"u8]));
    }

    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(count, data.Length - _offset);
            if (n <= 0) return 0;
            Array.Copy(data, _offset, buffer, offset, n);
            _offset += n;
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = Math.Min(buffer.Length, data.Length - _offset);
            if (n <= 0) return ValueTask.FromResult(0);
            data.AsSpan(_offset, n).CopyTo(buffer.Span);
            _offset += n;
            return ValueTask.FromResult(n);
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
