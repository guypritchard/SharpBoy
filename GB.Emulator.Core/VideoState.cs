using System;

namespace GB.Emulator.Core
{
    /// <summary>An immutable view of the video hardware at one instant.</summary>
    public sealed class VideoState
    {
        internal const int DataLength = 0x2000 + 0xA0 + 0x0C;
        private readonly byte[] data;

        internal VideoState(MemoryMap memory)
        {
            this.data = GC.AllocateUninitializedArray<byte>(DataLength);
            memory.CopyVideoMemoryTo(this.data);
        }

        public VideoState(ReadOnlySpan<byte> memory)
        {
            if (memory.Length < 0x10000)
                throw new ArgumentException("A full memory snapshot is required.", nameof(memory));

            this.data = GC.AllocateUninitializedArray<byte>(DataLength);
            memory.Slice(0x8000, 0x2000).CopyTo(this.data);
            memory.Slice(0xFE00, 0xA0).CopyTo(this.data.AsSpan(0x2000));
            memory.Slice(0xFF40, 0x0C).CopyTo(this.data.AsSpan(0x20A0));
        }

        public byte LcdControl => this.data[0x20A0];
        public byte ScrollY => this.data[0x20A2];
        public byte ScrollX => this.data[0x20A3];
        public byte BackgroundPalette => this.data[0x20A7];

        internal VideoMemoryView AsView() => new(this.data);

        public byte this[int address] => this.AsView()[address];
    }

    // A synchronous borrowed view. It cannot be retained on the heap or across await.
    internal readonly ref struct VideoMemoryView
    {
        private readonly ReadOnlySpan<byte> data;
        internal VideoMemoryView(ReadOnlySpan<byte> data) => this.data = data;

        public byte this[int address] => address switch
        {
            >= 0x8000 and <= 0x9FFF => this.data[address - 0x8000],
            >= 0xFE00 and <= 0xFE9F => this.data[0x2000 + address - 0xFE00],
            >= 0xFF40 and <= 0xFF4B => this.data[0x20A0 + address - 0xFF40],
            _ => throw new ArgumentOutOfRangeException(nameof(address), "Address is outside video hardware.")
        };
    }
}
