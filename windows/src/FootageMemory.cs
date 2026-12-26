namespace Rewind;

/// The memory a replay's frames are kept in, in blocks that are used again and again. As an array per frame, .NET only
/// cleared old frames away once there were as many of them as there was footage, so a replay took twice its size.
///
/// A block is used again once nobody holds a frame in it. One that's never let go of is safe: .NET clears it away.
sealed class FootageMemory(int blockSize)
{
    public sealed class Block(FootageMemory owner, int size)
    {
        public readonly byte[] Data = GC.AllocateUninitializedArray<byte>(size, pinned: true);
        public int Used;
        int holders = 1;
        public void Acquire() => Interlocked.Increment(ref holders);
        public void Release() { if (Interlocked.Decrement(ref holders) == 0) owner.Free(this); }
        public void Reuse() { Used = 0; holders = 1; }
    }

    const int MostFree = 4;
    readonly object gate = new();
    readonly Stack<Block> free = new();
    Block? current;
    /// How many blocks were ever made (self-test).
    public int Made { get; private set; }

    /// A copy of `frame` in here. Release it when it's no longer needed.
    public EncodedFrame Keep(EncodedFrame frame)
    {
        lock (gate)
        {
            if (current == null || current.Data.Length - current.Used < frame.Size)
            {
                current?.Release();
                if (frame.Size <= blockSize && free.TryPop(out var again)) (current = again).Reuse();
                else { current = new Block(this, Math.Max(blockSize, frame.Size)); Made++; }
            }
            var place = current.Data.AsMemory(current.Used, frame.Size);
            frame.Data.CopyTo(place);
            current.Used += frame.Size;
            current.Acquire();
            return new EncodedFrame(frame.Pts, frame.IsKey, place, frame.Config) { Block = current };
        }
    }

    /// Lets go of what isn't in use.
    public void Clear()
    {
        lock (gate)
        {
            current?.Release();
            current = null;
            free.Clear();
        }
    }

    void Free(Block block)
    {
        lock (gate) if (free.Count < MostFree && block.Data.Length == blockSize) free.Push(block);
    }
}
