#if !NET11_0_OR_GREATER
using System.Buffers;
using System.IO.Compression;
using CommonFury.Binary;

namespace CommonFury.Compression;

public static partial class RawDeflate
{
    private readonly struct Inflater : IDisposable
    {
        private readonly StrictInput input;
        private readonly DeflateStream stream;

        internal Inflater(ReadOnlySpan<byte> compressed, bool zeroHistory)
        {
            input = new StrictInput(compressed, zeroHistory);
            stream = new DeflateStream(input, CompressionMode.Decompress);
            if (!zeroHistory)
                return;

            byte[] history = ArrayPool<byte>.Shared.Rent(HistorySize);
            try
            {
                stream.ReadExactly(history.AsSpan(0, HistorySize));
            }
            finally
            {
                Return(history);
            }
        }

        internal ReadOnlySpan<byte> Remaining => input.Remaining;

        internal int Read(Span<byte> buffer)
        {
            try { return stream.Read(buffer); }
            catch (InvalidDataException exception) when (!input.Truncated)
            { throw new InvalidDataException($"Corrupt DEFLATE stream: decoding fails after {input.ValidOutput()} output bytes.", exception); }
        }

        public void Dispose() => stream.Dispose();
    }

    // DeflateStream buffers input and exposes neither its terminal state nor unused bytes.
    // Withhold the last byte until a separate read: a decoder that finishes earlier has trailing data,
    // even if that data fits in its read-ahead buffer. A request beyond the last byte means truncation.
    // The byte before a possible Adler-32 trailer is withheld the same way, so a decoder that stops right
    // after it has ended exactly four bytes before the end.
    // This keeps bulk reads and strict framing without reflection or process-wide AppContext switches.
    // The input copy is rented and returned on disposal, so large resources do not allocate a fresh array per decode.
    private sealed class StrictInput : Stream
    {
        private readonly byte[] compressed;
        private readonly int length;
        private readonly bool zeroHistory;
        private int historyPosition;
        private int position;

        internal StrictInput(ReadOnlySpan<byte> data, bool zeroHistory)
        {
            compressed = ArrayPool<byte>.Shared.Rent(data.Length);
            data.CopyTo(compressed);
            (length, this.zeroHistory) = (data.Length, zeroHistory);
            historyPosition = zeroHistory ? 0 : HistoryBlock.Length;
        }

        // Decodes again one byte at a time, which only a failed stream pays for, to locate the failure exactly.
        internal long ValidOutput()
        {
            using var input = new StrictInput(compressed.AsSpan(0, length), zeroHistory);
            using var inflater = new DeflateStream(input, CompressionMode.Decompress);
            Span<byte> one = stackalloc byte[1];
            long count = zeroHistory ? -HistorySize : 0;
            try
            {
                while (inflater.Read(one) == 1)
                    count++;
            }
            catch (InvalidDataException) { }
            return Math.Max(count, 0);
        }

        internal ReadOnlySpan<byte> Remaining => compressed.AsSpan(position, length - position);
        internal bool Truncated { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty)
                return 0;
            if (historyPosition < HistoryBlock.Length)
            {
                int count = Math.Min(buffer.Length, HistoryBlock.Length - historyPosition);
                HistoryBlock.AsSpan(historyPosition, count).CopyTo(buffer);
                historyPosition += count;
                return count;
            }

            Truncated = position >= length;
            BinaryLayout.Require(!Truncated, "Truncated DEFLATE stream.");
            int end = position < length - TrailerSize - 1 ? length - TrailerSize - 1
                : position < length - TrailerSize ? length - TrailerSize
                : position < length - 1 ? length - 1 : length;
            int copied = Math.Min(buffer.Length, end - position);
            compressed.AsSpan(position, copied).CopyTo(buffer);
            position += copied;
            return copied;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && position >= 0)
            {
                position = -1;
                ArrayPool<byte>.Shared.Return(compressed);
            }
            base.Dispose(disposing);
        }
    }
}
#endif
