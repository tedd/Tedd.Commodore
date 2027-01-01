using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Tedd.Commodore.Emulator.Machines;

namespace Tedd.Commodore.SpeedLab;

/// <summary>Commands: time, hash, compare, diff, png, --harness (DotNetLab). See README.md.</summary>
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        switch (args.FirstOrDefault())
        {
            case "time":
                return Time(Select(args, Workloads.Bench), args);
            case "hash":
                return Hash(Select(args, Workloads.All.ToArray()), args.Contains("--clock"));
            case "compare":
                return Compare(args[1], args[2]);
            case "diff":
                return Diff(Select(args, Workloads.All.ToArray()), Option(args, "--frames", 0), Option(args, "--every", 1), args.Contains("--writes"));
            case "png":
                return Png(Workloads.All.Single(w => w.Id == args[1]), int.Parse(args[2]), args[3]);
#if DOTNETLAB
            case "--harness":
                await LabScenarios.Host(args[1]).RunOwnedAsync();
                return 0;
            case "listen":
                await LabScenarios.Host(args[1]).ListenAsync(default);
                return 0;
#endif
            default:
                await Console.Error.WriteLineAsync("usage: SpeedLab time [filter] [--frames n] [--runs n] [--seconds n] | hash [filter] [--clock] | compare file1 file2 | diff [filter] [--frames n] [--every n] [--writes] | png workload frame file | --harness workspace");
                return 2;
        }
    }

    private static Workload[] Select(string[] args, Workload[] all)
    {
        if (args.Length < 2 || args[1].StartsWith("--", StringComparison.Ordinal)) return all;
        var filter = new Regex("^(" + args[1].Replace("*", ".*").Replace(',', '|') + ")$");
        return Workloads.All.Where(w => filter.IsMatch(w.Id)).ToArray();
    }

    private static int Option(string[] args, string name, int value)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 ? int.Parse(args[i + 1]) : value;
    }

    /// <summary>Median and minimum time of a frame. For quick checks; DotNetLab makes the decisions.</summary>
    private static int Time(Workload[] workloads, string[] args)
    {
        int frames = Option(args, "--frames", 100), runs = Option(args, "--runs", 9);
        Console.WriteLine($"{"workload",-14}{"median us/frame",18}{"min us/frame",15}{"x real time",14}{"bytes/frame",14}");
        foreach (var w in workloads)
        {
            var m = w.Create();
            if (m is null) { Console.WriteLine($"{w.Id,-14}{"(files missing)",18}"); continue; }
            var samples = new short[4096];
            int frame = 0;
            for (; frame < w.WarmupFrames; frame++) RunFrame(w, m, frame, samples);
            int seconds = Option(args, "--seconds", 0);          // a fixed duration, for a profiler
            for (long begin = Stopwatch.GetTimestamp(); Stopwatch.GetElapsedTime(begin).TotalSeconds < seconds;)
                RunFrame(w, m, frame++, samples);
            var times = new double[runs];
            long allocated = 0;
            for (int r = -2; r < runs; r++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < frames; i++) RunFrame(w, m, frame++, samples);
                double us = Stopwatch.GetElapsedTime(start).TotalMicroseconds / frames;
                if (r >= 0) { times[r] = us; allocated += GC.GetAllocatedBytesForCurrentThread() - before; }
            }
            Array.Sort(times);
            double median = times[runs / 2];
            Console.WriteLine($"{w.Id,-14}{median,18:F1}{times[0],15:F1}{1e6 / m.CurrentFrameRate / median,14:F1}{allocated / ((long)runs * frames),14}{(w.Check?.Invoke(m) is { } e ? "  ERROR " + e : "")}");
        }
        return 0;
    }

    public static void RunFrame(Workload w, CommodoreMachine m, int frame, short[] samples)
    {
        w.BeforeFrame?.Invoke(m, frame);
        m.RunFrame();
        while (m.Audio.Read(samples) > 0) { }
    }

    /// <summary>One line per workload and per 50 frames: the hash of everything that is visible from outside.</summary>
    private static int Hash(Workload[] workloads, bool clock)
    {
        var lines = new string?[workloads.Length];
        Parallel.For(0, workloads.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount * 3 / 4) }, i =>
        {
            var w = workloads[i];
            var m = w.Create();
            if (m is null) { lines[i] = w.Id + " missing"; return; }
            var hash = new StateHash();
            var text = new System.Text.StringBuilder();
            for (int f = 0; f < w.HashFrames; f++)
            {
                w.BeforeFrame?.Invoke(m, f);
                m.TypeText("");                                  // RunFrame feeds the keyboard buffer, Clock does not
                if (clock) ClockFrame(m); else m.RunFrame();
                hash.AddFrame(m, f % 10 == 9);
                if (f % 50 == 49) text.Append(w.Id).Append(' ').Append(f + 1).Append(' ').AppendLine(hash.Value.ToString("x16"));
            }
            if (w.Check?.Invoke(m) is { } error) text.Append(w.Id).Append(" ERROR ").AppendLine(error);
            lines[i] = text.ToString().TrimEnd();
        });
        foreach (var l in lines) Console.WriteLine(l);
        return 0;
    }

    /// <summary>One frame with the cycle path: the reference for RunFrame.</summary>
    private static void ClockFrame(CommodoreMachine m)
    {
        bool done = false;
        void Done() => done = true;
        m.Vic.FrameCompleted += Done;
        while (!done) m.Clock();
        m.Vic.FrameCompleted -= Done;
    }

    private static int Compare(string file1, string file2)
    {
        var a = File.ReadAllLines(file1);
        var b = File.ReadAllLines(file2);
        int same = 0, errors = 0;
        foreach (var group in a.Select(l => l.Split(' ')).GroupBy(p => p[0]))
        {
            var other = b.Select(l => l.Split(' ')).Where(p => p[0] == group.Key).ToDictionary(p => p[1], p => p.Length > 2 ? p[2] : "");
            var bad = group.FirstOrDefault(p => other.TryGetValue(p[1], out var h) == false || h != (p.Length > 2 ? p[2] : ""));
            if (bad is null) { same++; continue; }
            errors++;
            Console.WriteLine($"{group.Key}: different in the 50 frames before frame {bad[1]}");
        }
        Console.WriteLine($"{same} workloads equal, {errors} different");
        return errors == 0 ? 0 : 1;
    }

    /// <summary>
    /// Runs every workload with RunFrame and with Clock side by side and names the first fields that differ.
    /// <paramref name="writes"/> also names the first I/O write that differs; an observer of the writes keeps the
    /// chips in step, so an error can hide from it.
    /// </summary>
    private static int Diff(Workload[] workloads, int frames, int every, bool writes)
    {
        int errors = 0;
        Parallel.ForEach(workloads, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount * 3 / 4) }, w =>
        {
            CommodoreMachine? a = w.Create(), b = w.Create();
            if (a is null || b is null) { Console.WriteLine(w.Id + ": files missing"); return; }
            // The writes to I/O registers of the current frame: the first different one is where to look.
            List<string> writesA = new(), writesB = new();
            if (writes)
            {
                a.IoWriteObserver = (address, value) => writesA.Add($"${address:X4}={value:X2} in CPU cycle {a.Cpu.Cycles}");
                b.IoWriteObserver = (address, value) => writesB.Add($"${address:X4}={value:X2} in CPU cycle {b.Cpu.Cycles}");
            }
            for (int f = 0; f < (frames > 0 ? frames : w.HashFrames); f++)
            {
                writesA.Clear();
                writesB.Clear();
                w.BeforeFrame?.Invoke(a, f);
                w.BeforeFrame?.Invoke(b, f);
                a.TypeText("");
                b.TypeText("");
                ClockFrame(a);
                a.TypeText("");
                b.RunFrame();
                if (f % every != every - 1) continue;
                var found = StateDiff.Compare(a, b);
                // Only RunFrame keeps these two.
                found.RemoveAll(l => l.Contains(".FrameDone:") || l.Contains("<FrameDone>") || l.Contains("<Frames>") || l.Contains(".Frames:"));
                if (found.Count == 0) continue;
                lock (workloads)
                {
                    errors++;
                    Console.WriteLine($"{w.Id}: frame {f}");
                    foreach (var l in found) Console.WriteLine("    " + l);
                    if (!writes) return;
                    int i = 0;
                    while (i < writesA.Count && i < writesB.Count && writesA[i] == writesB[i]) i++;
                    Console.WriteLine($"    I/O write {i}: {writesB.ElementAtOrDefault(i)}, expected {writesA.ElementAtOrDefault(i)}; before: {(i > 0 ? writesA[i - 1] : "none")}");
                }
                return;
            }
        });
        Console.WriteLine($"{workloads.Length - errors} workloads equal, {errors} different");
        return errors == 0 ? 0 : 1;
    }

    private static int Png(Workload w, int frames, string file)
    {
        var m = w.Create()!;
        for (int f = 0; f < frames; f++) { w.BeforeFrame?.Invoke(m, f); m.RunFrame(); }
        Tedd.Commodore.Emulator.Tools.PngWriter.Save(file, m.Vic.CurrentFrameWidth, m.Vic.CurrentFrameHeight, m.Vic.Frame.AsSpan(0, m.Vic.CurrentFrameWidth * m.Vic.CurrentFrameHeight).ToArray());
        Console.WriteLine(m.GetScreenText());
        return 0;
    }
}
