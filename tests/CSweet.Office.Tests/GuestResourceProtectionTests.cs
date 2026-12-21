using CSweet.Office.RuntimeGuest;

namespace CSweet.Office.Tests;

public sealed class GuestResourceProtectionTests
{
    [Theory]
    [InlineData(134, null, 72, "workload-process-limit-observed")]
    [InlineData(134, null, 0, "process-exited")]
    [InlineData(0, null, 72, "process-exited")]
    [InlineData(137, "workload-memory-limit-exceeded", 72, "workload-memory-limit-exceeded")]
    public void Process_denials_are_diagnostic_and_preserve_kernel_memory_evidence(
        int exitCode, string? memoryFailure, long denials, string expected) =>
        Assert.Equal(expected, GuestBrokerSession.ExitReason(exitCode, memoryFailure, denials));

    [Fact]
    public void Only_the_kernel_max_counter_records_process_or_thread_denials()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Assert.Equal(0, GuestWorkloadSupervisor.ReadProcessLimitDenials(directory.FullName));
            var path = Path.Combine(directory.FullName, "pids.events");
            File.WriteAllText(path, "other 512\nmax unknown\n");
            Assert.Equal(0, GuestWorkloadSupervisor.ReadProcessLimitDenials(directory.FullName));
            File.WriteAllText(path, "other 512\nmax 72\n");
            Assert.Equal(72, GuestWorkloadSupervisor.ReadProcessLimitDenials(directory.FullName));
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(1024, 1024, 768)]
    [InlineData(4096, 4096, 3072)]
    [InlineData(8192, 4096, 3072)]
    public void Guest_reserves_supervision_capacity_and_never_exceeds_authorized_memory(long physical, long authorized, long expected)
        => Assert.Equal(expected * 1024 * 1024, GuestWorkloadSupervisor.WorkloadMemoryBudget(physical * 1024 * 1024, authorized * 1024 * 1024));

    [Fact]
    public void Insufficient_guest_capacity_fails_before_launch() => Assert.Throws<InvalidDataException>(() =>
        GuestWorkloadSupervisor.WorkloadMemoryBudget(384 * 1024 * 1024, 1024 * 1024 * 1024));
}
