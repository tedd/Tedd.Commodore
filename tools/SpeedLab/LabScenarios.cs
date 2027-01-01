#if DOTNETLAB
using System;
using System.Linq;
using Tedd.Commodore.Emulator.Machines;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Harness;

namespace Tedd.Commodore.SpeedLab;

/// <summary>The workloads as DotNetLab scenarios. One operation is one frame.</summary>
internal static class LabScenarios
{
    public static HarnessHost Host(string workspace)
    {
        var registry = new ScenarioRegistry();
        foreach (var w in Workloads.Bench)
            registry.Register(new FrameScenario(w));
        return new HarnessHost(registry, workspace);
    }

    private sealed class FrameScenario(Workload workload) : ISynchronousScenario
    {
        private readonly short[] _samples = new short[4096];
        private CommodoreMachine? _machine;
        private int _frame, _completed;
        private long _startCycles, _expected;

        public ScenarioDescriptor Describe() => new(
            Id: "frame." + workload.Id, Version: "1.0", InputHash: Wire.Hash(new { workload.Id, workload.WarmupFrames }),
            ResetLevel: ResetLevel.LogicalState, Affinity: ThreadAffinity.Any, IsAsync: false,
            CompletedWorkDefinition: "One emulated video frame", Variants: ["baseline"]);

        public void Prepare(ScenarioContext context)
        {
            _machine = workload.Create() ?? throw new InvalidOperationException("Files of the workload are missing: " + workload.Id);
            for (_frame = 0; _frame < workload.WarmupFrames; _frame++)
                Program.RunFrame(workload, _machine, _frame, _samples);
        }

        public void Reset(ResetContext context) => _completed = 0;

        public long ExecuteBatch(int operationCount)
        {
            var m = _machine!;
            _startCycles = m.Cycles;
            for (int i = 0; i < operationCount; i++)
                Program.RunFrame(workload, m, _frame++, _samples);
            _completed = operationCount;
            _expected = (long)operationCount * m.CurrentCyclesPerFrame;
            return operationCount;
        }

        public ValidationResult Validate()
        {
            long cycles = _machine!.Cycles - _startCycles;
            string? error = cycles != _expected ? $"{cycles} cycles for {_completed} frames, expected {_expected}" : workload.Check?.Invoke(_machine);
            return new(error is null, error);
        }

        public void Cleanup() => _machine = null;
    }
}
#endif
