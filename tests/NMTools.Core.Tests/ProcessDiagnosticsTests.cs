using NMTools.App.Infrastructure;

namespace NMTools.Core.Tests;

public sealed class ProcessDiagnosticsTests
{
    [Fact]
    public void Describe_ContainsPriorityWorkingSetAndThreadPriority()
    {
        var text = ProcessDiagnostics.Describe();

        Assert.Contains("priorityClass=", text);
        Assert.Contains("workingSetMb=", text);
        Assert.Contains("threadPriority=", text);
    }
}
