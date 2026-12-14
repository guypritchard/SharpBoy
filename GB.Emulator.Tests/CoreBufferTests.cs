using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using GB.Emulator.Core;
using GB.Emulator.Core.InputOutput;
using GB.Emulator.Core.Rendering;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GB.Emulator.Tests;

[TestClass]
public class CoreBufferTests
{
    private static Gameboy VideoMachine(byte lcdc = 0xF7)
    {
        var machine = new Gameboy(); machine.Load(new Cartridge { Data = new byte[32768] });
        machine.RunStep();
        for (int i = 0; i < 8192; i++) machine.Memory.Write8((byte)(i * 37 ^ i >> 3), (ushort)(0x8000 + i));
        for (int i = 0; i < 160; i++) machine.Memory.Write8((byte)(i * 13), (ushort)(0xFE00 + i));
        machine.Memory.Write8(0xE4, 0xFF47); machine.Memory.Write8(0xD2, 0xFF48); machine.Memory.Write8(0x39, 0xFF49);
        machine.Memory.Write8(7, 0xFF43); machine.Memory.Write8(11, 0xFF42);
        machine.Memory.Write8(47, 0xFF4B); machine.Memory.Write8(35, 0xFF4A);
        machine.Memory.Write8(lcdc, 0xFF40);
        return machine;
    }

    [TestMethod]
    [DataRow(0x91)] [DataRow(0xF7)] [DataRow(0x83)] [DataRow(0)]
    public void CallerPixelsMatchMappedSnapshotAndKeepTailUntouched(int lcdc)
    {
        var machine = VideoMachine((byte)lcdc);
        byte[] expected = new byte[160 * 144];
        // Build the independent mapped-memory snapshot, including live LCD registers.
        var memory = new byte[65536];
        for (int address = 0; address < memory.Length; address++) memory[address] = machine.Memory.Peek((ushort)address);
        var snapshot = new VideoState(memory);
        DmgScreenRenderer.RenderScreen(snapshot, expected);
        Memory<byte> pixels = new byte[expected.Length + 16]; pixels.Span.Fill(0x7F);
        machine.RenderScreen(pixels.Span);
        Assert.IsTrue(expected.AsSpan().SequenceEqual(pixels.Span[..expected.Length]));
        foreach (byte tail in pixels.Span[expected.Length..]) Assert.AreEqual((byte)0x7F, tail);
        machine.Memory.Write8(0, 0x8000);
        Assert.AreEqual(memory[0x8000], snapshot[0x8000], "Owned snapshots must remain detached.");
        AssertZeroAllocation(() => machine.RenderScreen(pixels.Span), 64);
    }

    [TestMethod]
    [DataRow(0x03)] [DataRow(0x13)]
    public void CallerMemorySnapshotIncludesBankedCartridgeRamAndLiveRegisters(int type)
    {
        byte[] rom = new byte[65536];
        for (int bank = 0; bank < 4; bank++) Array.Fill(rom, (byte)bank, bank * 16384, 16384);
        rom[0x147] = (byte)type; rom[0x148] = 1; rom[0x149] = 3;
        var machine = new Gameboy(); machine.Load(new Cartridge { Data = rom }); machine.RunStep();
        machine.Memory.Write8(0x0A, 0x0000); machine.Memory.Write8(2, 0x2000);
        machine.Memory.Write8(1, 0x6000); machine.Memory.Write8(1, 0x4000);
        machine.Memory.Write8(0x5A, 0xA000); machine.Memory.Write8(0x91, 0xFF40);
        machine.Video.Step(456 * 3);
        Memory<byte> destination = new byte[65536 + 8]; destination.Span.Fill(0x7F);
        machine.Memory.CopySnapshotTo(destination.Span);
        Assert.AreEqual((byte)2, destination.Span[0x4000]); Assert.AreEqual((byte)0x5A, destination.Span[0xA000]);
        for (int i = 0; i < 65536; i++) Assert.AreEqual(machine.Memory.Peek((ushort)i), destination.Span[i], $"Address {i:X4}");
        foreach (byte tail in destination.Span[65536..]) Assert.AreEqual((byte)0x7F, tail);
        machine.Memory.Write8(0x44, 0xA000);
        Assert.AreEqual((byte)0x5A, destination.Span[0xA000]);
        AssertZeroAllocation(() => machine.Memory.CopySnapshotTo(destination.Span), 256);
    }

    [TestMethod]
    public void InspectionOverlaysPreservePriorityAndNeverUseSideEffectingReads()
    {
        foreach (bool priority in new[] { false, true })
        {
            var machine = VideoMachine(0x91);
            var overlay = new InspectionOverlay(0x8000, 0x8001, 0xAA);
            var palette = new InspectionOverlay(0xFF47, 0xFF47, 0x1B);
            machine.Memory.AddDevice(overlay, takePriority: priority); machine.Memory.AddDevice(palette, takePriority: true);
            var snapshot = machine.CaptureVideoState();
            Assert.AreEqual(machine.Memory.Peek(0x8000), snapshot[0x8000]);
            Assert.AreEqual((byte)0x1B, snapshot.BackgroundPalette);
            byte[] expected = new byte[23040], actual = new byte[23040];
            DmgScreenRenderer.RenderScreen(snapshot, expected); machine.RenderScreen(actual);
            Assert.IsTrue(expected.AsSpan().SequenceEqual(actual));
            byte[] mapped = new byte[65536]; machine.Memory.CopySnapshotTo(mapped);
            Assert.AreEqual(machine.Memory.Peek(0x8000), mapped[0x8000]);
            Assert.AreEqual(0, overlay.Reads); Assert.AreEqual(0, palette.Reads);
            AssertZeroAllocation(() => machine.RenderScreen(actual), 64);
        }
    }

    [TestMethod]
    public void UndersizedDestinationsFailBeforeWriting()
    {
        var machine = VideoMachine();
        byte[] pixels = new byte[23039], memory = new byte[65535]; Array.Fill(pixels, (byte)0x7F); Array.Fill(memory, (byte)0x7F);
        Assert.ThrowsExactly<ArgumentException>(() => machine.RenderScreen(pixels));
        Assert.ThrowsExactly<ArgumentException>(() => machine.Memory.CopySnapshotTo(memory));
        Assert.IsTrue(Array.TrueForAll(pixels, value => value == 0x7F));
        Assert.IsTrue(Array.TrueForAll(memory, value => value == 0x7F));
    }

    [TestMethod]
    public void FastInterruptServiceAllocatesNothingAndPreservesTraceLabels()
    {
        for (int bit = 0; bit < 5; bit++)
        {
            var rom = new byte[32768]; int vector = 0x40 + bit * 8;
            rom[vector] = 0xD9; rom[0x100] = 0xFB;
            var machine = new Gameboy(); machine.Load(new Cartridge { Data = rom }); machine.RunStep(); machine.RunStep();
            machine.Memory.Write8((byte)(1 << bit), 0xFFFF);
            machine.Memory.Write8((byte)(1 << bit), 0xFF0F);
            Assert.AreEqual($"INT 0x{vector:X2}", machine.Step().Instruction.Name);
            machine.RunStep();
            AssertZeroAllocation(() =>
            {
                machine.Memory.Write8((byte)(1 << bit), 0xFF0F);
                machine.RunStep(); machine.RunStep();
            }, 4096);
            Assert.AreEqual((ushort)0x102, machine.Cpu.Registers.PC);
        }
    }

    private static void AssertZeroAllocation(Action operation, int iterations)
    {
        // Avoid counting the test runner's ambient diagnostics on its shared worker.
        // Machine access stays serialized; only this thread executes the operation.
        long allocated = -1; Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                for (int i = 0; i < 64; i++) operation();
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < iterations; i++) operation();
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            }
            catch (Exception ex) { failure = ex; }
        }) { IsBackground = true };
        thread.Start(); Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)), "Buffer check timed out.");
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        Assert.AreEqual(0L, allocated, "The warmed synchronous path must not allocate managed objects.");
    }

    private sealed class InspectionOverlay(ushort start, ushort end, byte value) : IInspectableMemoryRange
    {
        public ushort Start => start;
        public ushort End => end;
        public int Reads { get; private set; }
        public byte Peek(ushort address) => value;
        public byte Read8(ushort address) { Reads++; return 0; }
        public void Write8(ushort address, byte data) { }
    }
}
