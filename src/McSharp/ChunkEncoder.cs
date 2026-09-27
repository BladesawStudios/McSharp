using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using ZstdSharp.Unsafe;
using static ZstdSharp.Unsafe.Methods;

namespace McSharp;

/// <summary>
/// Writes <c>.chunk</c> terrain pages - caves, sky islands - with the chunk format's zstd codec.
/// </summary>
/// <remarks>
/// A chunk names its codec in the low two bits of its compression header: 0 stores the streams
/// as they are, 1 is zstd, 2 is MeshCodec, which is what every shipped page uses. The game's
/// loader (<c>game::cave::DecompressMeshCodec</c> over <c>nn::mc</c>, TotK 1.2.1) takes all
/// three, so a page can be written back without a MeshCodec geometry encoder. Confirmed in game:
/// every page of the Great Sky Island rewritten this way loads and draws.
///
/// The layout, from the game's code:
/// <list type="bullet">
/// <item>0x14 bytes: hash, vertex size, index size, decompressed size, work memory size;</item>
/// <item>a u16 of flags, the codec in its low two bits, then the first frame's two sizes as
/// 24-bit numbers;</item>
/// <item>frames, each opening with the next frame's two sizes as little-endian VBytes - zeroes
/// on the last. A frame is as long as the two sizes the frame before it gave.</item>
/// </list>
/// Under zstd the output is the index stream and then the vertices, 128 KB a block. A block is
/// either stored raw or compressed with the block API, the history running on across blocks,
/// and a compressed one is preceded by its length as a big-endian VByte. Which it is comes from
/// a bit per block read from the frame's last byte backwards, most significant first. A frame
/// takes blocks until it has consumed 0x25800 bytes.
///
/// It is not MeshCodec: at level 19 a page comes out around 40% larger than the shipped one,
/// and a resource size table entry that sized the old page will not fit it.
/// </remarks>
public static unsafe class ChunkEncoder
{
    private const int BlockMax = 0x20000;
    private const int FrameBudget = 0x25800;
    private const int HeaderSize = 0x1C;

    /// <summary>
    /// A page re-encoded with the zstd codec.
    /// </summary>
    /// <param name="original">The page as shipped; its header's hash and sizes are kept.</param>
    /// <param name="decompressed">
    /// The page's data as <see cref="MeshCodec.DecompressChunk(ReadOnlySpan{byte})"/> gives it:
    /// the vertices, then the indices.
    /// </param>
    /// <param name="level">The zstd level; 19 keeps a page closest to the shipped size.</param>
    public static byte[] Compress(ReadOnlySpan<byte> original, ReadOnlySpan<byte> decompressed, int level = 19)
    {
        if (!MeshCodec.TryReadChunkHeader(original, out ResChunkHeader header))
            throw new ArgumentException("Not a chunk page.", nameof(original));

        uint vSize = header.VertexOutputSize, iSize = header.IndexOutputSize;
        if (decompressed.Length < vSize + iSize)
            throw new ArgumentException("The data is shorter than the page's streams.", nameof(decompressed));

        // The game's order: the index stream, which sits after the vertices, then the vertices.
        List<(int Offset, int Length)> pieces = [];
        for (uint o = 0; o < iSize; o += BlockMax) pieces.Add(((int)(vSize + o), (int)Math.Min(BlockMax, iSize - o)));
        for (uint o = 0; o < vSize; o += BlockMax) pieces.Add(((int)o, (int)Math.Min(BlockMax, vSize - o)));

        List<(byte[] Data, bool Raw)> blocks = [];
        ZSTD_CCtx_s* cctx = ZSTD_createCCtx();
        if (cctx == null) throw new InvalidOperationException("Failed to create a zstd compression context.");
        try
        {
            nuint begun = ZSTD_compressBegin(cctx, level);
            if (ZSTD_isError(begun)) throw new InvalidOperationException($"zstd: {ZSTD_getErrorName(begun)}");

            byte[] scratch = new byte[BlockMax + 0x1000];
            fixed (byte* src = decompressed)
            fixed (byte* dst = scratch)
            {
                foreach (var (offset, length) in pieces)
                {
                    nuint n = ZSTD_compressBlock(cctx, dst, (nuint)scratch.Length, src + offset, (nuint)length);
                    if (ZSTD_isError(n)) throw new InvalidOperationException($"zstd: {ZSTD_getErrorName(n)}");

                    // Nothing produced means incompressible: stored raw, which the decoder
                    // inserts into its history just as the compressor kept it in its own.
                    blocks.Add(n == 0
                        ? (decompressed.Slice(offset, length).ToArray(), true)
                        : (scratch.AsSpan(0, (int)n).ToArray(), false));
                }
            }
        }
        finally
        {
            ZSTD_freeCCtx(cctx);
        }

        // Frames, cut where the game's loop stops reading one.
        List<byte[]> bodies = [];
        for (int b = 0; b < blocks.Count;)
        {
            List<byte> body = [];
            List<bool> raws = [];
            int consumed = 0;
            do
            {
                var (data, raw) = blocks[b++];
                if (!raw)
                {
                    byte[] length = VByteBigEndian(data.Length);
                    body.AddRange(length);
                    consumed += length.Length;
                }
                body.AddRange(data);
                consumed += data.Length;
                raws.Add(raw);
            } while (consumed < FrameBudget && b < blocks.Count);

            // One bit a block and one the loop reads ahead, from the last byte backwards.
            byte[] flags = new byte[(raws.Count + 1 + 7) / 8];
            for (int i = 0; i < raws.Count; i++)
                if (raws[i]) flags[flags.Length - 1 - i / 8] |= (byte)(0x80 >> (i % 8));
            body.AddRange(flags);
            bodies.Add([.. body]);
        }

        // Each frame opens with the sizes of the one after it, so they are built from the end.
        byte[][] frames = new byte[bodies.Count][];
        uint next = 0;
        for (int k = bodies.Count - 1; k >= 0; k--)
        {
            byte[] head = [.. VByteLittleEndian(next), .. VByteLittleEndian(0)];
            frames[k] = [.. head, .. bodies[k]];
            next = (uint)frames[k].Length;
        }

        int total = HeaderSize;
        foreach (byte[] f in frames) total += f.Length;
        byte[] file = new byte[total];

        original[..0x14].CopyTo(file);
        // The zstd decoder's workspace comes out of the page's work memory.
        uint work = Math.Max(header.WorkMemSize, 0x40000u);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(0x10), work);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x14), (ushort)CodecType.ZStandard);
        file[0x16] = (byte)next; file[0x17] = (byte)(next >> 8); file[0x18] = (byte)(next >> 16);
        // The first frame's second size, and so every frame's, is zero: no bit streams.

        int at = HeaderSize;
        foreach (byte[] f in frames)
        {
            f.CopyTo(file, at);
            at += f.Length;
        }
        return file;
    }

    private static byte[] VByteLittleEndian(uint v)
    {
        List<byte> o = [];
        do
        {
            byte b = (byte)(v & 0x7F);
            v >>= 7;
            if (v != 0) b |= 0x80;
            o.Add(b);
        } while (v != 0);
        return [.. o];
    }

    private static byte[] VByteBigEndian(int v)
    {
        List<byte> groups = [];
        do
        {
            groups.Insert(0, (byte)(v & 0x7F));
            v >>= 7;
        } while (v != 0);
        for (int i = 0; i < groups.Count - 1; i++) groups[i] |= 0x80;
        return [.. groups];
    }
}
