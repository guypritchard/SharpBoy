using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using System.Reflection;
using GB.Emulator.Core;
using GB.Emulator.Core.InputOutput;
using GB.Emulator.Core.Rendering;
using GB.Emulator.Hosting;

namespace SharpBoy.CoreBenchmarks;

internal static class Program
{
    public static void Main(string[] args)
    {
        // BDN discovers projects from the working directory. Source snapshots have
        // the same project name, so search only this harness's own directory.
        for (int i = 0; i + 1 < args.Length; i++)
            if (args[i] is "--artifacts" or "-a") args[i + 1] = Path.GetFullPath(args[i + 1]);
        string projectDirectory = typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "BenchmarkProjectDirectory").Value!;
        Directory.SetCurrentDirectory(projectDirectory);
        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }
}

internal static class Fixtures
{
    public static byte[] MixedRom()
    {
        var rom = new byte[32768];
        // Register/ALU, CB rotation, mapped RAM, conditional and unconditional branches.
        byte[] loop = [0x21,0x00,0xC0,0x06,0x13,0x0E,0x80,0x34,0x7E,0x80,0xCB,0x00,0x77,0x0D,0x20,0xF7,0x18,0xF3];
        loop.CopyTo(rom, 0x100);
        return rom;
    }

    public static Gameboy Machine(bool banked = false)
    {
        byte[] rom = MixedRom();
        if (banked)
        {
            Array.Resize(ref rom, 65536);
            rom[0x147] = 0x03; rom[0x148] = 1; rom[0x149] = 3;
        }
        var machine = new Gameboy(); machine.Load(new Cartridge { Data = rom });
        machine.RunStep(); // Select silent bus recording before fixture setup.
        if (banked)
        { machine.Memory.Write8(0x0A, 0); machine.Memory.Write8(2, 0x2000); machine.Memory.Write8(0x5A, 0xA000); }
        return machine;
    }

    public static void ConfigureVideo(Gameboy machine, bool objects)
    {
        for (int i = 0; i < 8192; i++) machine.Memory.Write8((byte)(i * 37 ^ i >> 3), (ushort)(0x8000 + i));
        for (int i = 0; i < 40; i++)
        {
            machine.Memory.Write8((byte)(16 + i % 18 * 8), (ushort)(0xFE00 + i * 4));
            machine.Memory.Write8((byte)(8 + i % 10 * 15), (ushort)(0xFE01 + i * 4));
            machine.Memory.Write8((byte)(i * 3), (ushort)(0xFE02 + i * 4));
            machine.Memory.Write8((byte)((i % 8) << 4), (ushort)(0xFE03 + i * 4));
        }
        foreach (ushort address in new ushort[] { 0xFF47, 0xFF48, 0xFF49 }) machine.Memory.Write8(0xE4, address);
        machine.Memory.Write8(7, 0xFF43); machine.Memory.Write8(13, 0xFF42);
        machine.Memory.Write8(57, 0xFF4B); machine.Memory.Write8(48, 0xFF4A);
        machine.Memory.Write8(objects ? (byte)0xF7 : (byte)0x91, 0xFF40);
    }
}

[MemoryDiagnoser]
public class CpuBenchmarks
{
    private Gameboy machine = null!;
    [Params("Mixed", "PublicSprite")] public string Workload { get; set; } = "Mixed";

    [GlobalSetup]
    public void Setup()
    {
        machine = new Gameboy();
        machine.Load(new Cartridge { Data = Workload == "Mixed" ? Fixtures.MixedRom() : File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SPRITE.GB")) });
        for (int i = 0; i < 100_000; i++) machine.RunStep();
    }

    [Benchmark(OperationsPerInvoke = 4096)]
    public long RunInstruction()
    {
        for (int i = 0; i < 4096; i++) machine.RunStep();
        return machine.EmulatedCycles;
    }
}

[MemoryDiagnoser]
public class InterruptBenchmarks
{
    private Gameboy machine = null!;
    [GlobalSetup]
    public void Setup()
    {
        var rom = new byte[32768];
        rom[0x40] = 0xD9; // RETI
        rom[0x100] = 0xFB; rom[0x101] = 0; rom[0x102] = 0x18; rom[0x103] = 0xFE;
        machine = new Gameboy(); machine.Load(new Cartridge { Data = rom });
        machine.RunStep(); machine.RunStep(); machine.Memory.Write8(1, 0xFFFF);
    }
    [Benchmark(OperationsPerInvoke = 1024)]
    public long ServiceInterruptAndReturn()
    {
        for (int i = 0; i < 1024; i++)
        { machine.Memory.Write8(1, 0xFF0F); machine.RunStep(); machine.RunStep(); }
        return machine.EmulatedCycles;
    }
}

[MemoryDiagnoser]
public class VideoBenchmarks
{
    private Gameboy machine = null!;
    private readonly byte[] pixels = new byte[160 * 144];
    [Params(false, true)] public bool ObjectsAndWindow { get; set; }
    [GlobalSetup]
    public void Setup() { machine = Fixtures.Machine(); Fixtures.ConfigureVideo(machine, ObjectsAndWindow); }
    [Benchmark(Baseline = true)]
    public byte CaptureAndRender()
    { DmgScreenRenderer.RenderScreen(machine.CaptureVideoState(), pixels); return pixels[1234]; }
#if CORE_SPAN_EXPERIMENT
    [Benchmark]
    public byte RenderIntoCallerBuffer()
    { machine.RenderScreen(pixels); return pixels[1234]; }
#endif
}

[MemoryDiagnoser]
public class MemoryBenchmarks
{
    private Gameboy machine = null!;
    private readonly Memory<byte> destination = new byte[65536];
    [Params(false, true)] public bool BankedCartridge { get; set; }
    [GlobalSetup]
    public void Setup() { machine = Fixtures.Machine(BankedCartridge); Fixtures.ConfigureVideo(machine, true); }
    [Benchmark(Baseline = true)] public byte[] OwnedSnapshot() => machine.Memory.Snapshot();
#if CORE_SPAN_EXPERIMENT
    [Benchmark] public byte CopyIntoCallerMemory()
    { machine.Memory.CopySnapshotTo(destination.Span); return destination.Span[0x8000]; }
#endif
}

[MemoryDiagnoser]
public class AudioBenchmarks
{
    private Apu apu = null!;
    private long checksum;
    [GlobalSetup]
    public void Setup()
    {
        apu = new Apu(); apu.SamplesReady += Consume;
        apu.Write8(0xFF26, 0x80); apu.Write8(0xFF24, 0x77); apu.Write8(0xFF25, 0xFF);
        // Fixed envelope and disabled length counter keep the workload sounding
        // throughout warmup/measurement instead of decaying into silence.
        apu.Write8(0xFF11, 0x80); apu.Write8(0xFF12, 0xF0); apu.Write8(0xFF13, 0x40); apu.Write8(0xFF14, 0x87);
    }
    private void Consume(ReadOnlyMemory<short> samples) => checksum += samples.Span[0];
    [Benchmark] public long SynthesizeFrame() { apu.Step(70_224); return checksum; }
}

[MemoryDiagnoser]
public class HostBenchmarks
{
    private EmulationHost host = null!;
    [GlobalSetup]
    public void Setup()
    {
        var machine = new Gameboy();
        host = new(machine, options: new() { HistoryCapacity = 0, MaximumAdvanceDuration = TimeSpan.FromSeconds(1) });
        host.Load(new Cartridge { Data = Fixtures.MixedRom() });
        machine.RunStep(); Fixtures.ConfigureVideo(machine, true); host.Resume();
        for (int i = 0; i < 10; i++) host.Advance(TimeSpan.FromSeconds(70_224d / 4_194_304));
    }
    [Benchmark] public VideoFrame? AdvanceAndPublishFrame()
    { host.Advance(TimeSpan.FromSeconds(70_224d / 4_194_304)); return host.LatestFrame; }
    [GlobalCleanup] public void Cleanup() => host.Dispose();
}
