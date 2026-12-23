using System.IO.Compression;
using System.Text;

namespace DotNetBundleStudio;

// Independent decoder for the local, premultiplied BGRA animation resource.
internal sealed class GuardianFramePack : IDisposable
{
    private readonly Stream stream;
    private readonly long[] offsets;
    private readonly int[] lengths;
    private readonly byte[] compressed;
    public int Width { get; }
    public int Height { get; }
    public int Fps { get; }
    public int Count => offsets.Length;
    public int FrameSize => checked(Width * Height * 4);

    public GuardianFramePack(Stream source)
    {
        stream = source;
        try
        {
            using var reader = new BinaryReader(stream, Encoding.UTF8, true);
            if (!reader.ReadBytes(4).SequenceEqual("YAI1"u8.ToArray())) throw new InvalidDataException("Guardian frame header.");
            Width = reader.ReadInt32(); Height = reader.ReadInt32(); Fps = reader.ReadInt32(); int count = reader.ReadInt32();
            if (Width is < 1 or > 1024 || Height is < 1 or > 1024 || Fps is < 1 or > 60 || count is < 1 or > 600)
                throw new InvalidDataException("Guardian frame parameters.");
            lengths = new int[count]; offsets = new long[count];
            for (int i = 0; i < count; i++)
            {
                lengths[i] = reader.ReadInt32();
                if (lengths[i] <= 0 || lengths[i] > FrameSize + 65536) throw new InvalidDataException("Guardian frame length.");
            }
            long position = stream.Position;
            for (int i = 0; i < count; i++) { offsets[i] = position; position = checked(position + lengths[i]); }
            if (position != stream.Length) throw new InvalidDataException("Guardian resource size.");
            compressed = new byte[lengths.Max()];
        }
        catch { stream.Dispose(); throw; }
    }

    public void Decode(int frame, byte[] target)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frame);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frame, Count);
        if (target.Length != FrameSize) throw new ArgumentException("Guardian frame buffer size.", nameof(target));
        stream.Position = offsets[frame];
        stream.ReadExactly(compressed.AsSpan(0, lengths[frame]));
        using var input = new MemoryStream(compressed, 0, lengths[frame], false);
        using var z = new ZLibStream(input, CompressionMode.Decompress);
        z.ReadExactly(target);
        if (z.ReadByte() != -1) throw new InvalidDataException("Guardian frame expands beyond declared size.");
    }
    public void Dispose() => stream.Dispose();
}
