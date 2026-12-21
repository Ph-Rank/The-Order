using System.Text.Json;

namespace TheOrder.Application;

// Measure the actual UTF-8 wire format with the caller's converters, including indentation.
// The serializer needs only its normal streaming buffer, even for a full library.
public static class JsonSize
{
    public static int Bytes<T>(T value, JsonSerializerOptions? options = null)
    {
        using var counter = new Counter();
        JsonSerializer.Serialize(counter, value, options);
        return (int)Math.Min(int.MaxValue, counter.Length);
    }

    private sealed class Counter : Stream
    {
        private long bytes;

        public override long Length => bytes;

        public override void Write(ReadOnlySpan<byte> buffer) => bytes += buffer.Length;
        public override void Write(byte[] buffer, int offset, int count) => bytes += count;

        public override bool CanWrite => true;

        public override void Flush() { }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override long Position { get => bytes; set => throw new NotSupportedException(); }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
