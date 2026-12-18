using System.Diagnostics;

namespace NMTools.App.Infrastructure;

/// <summary>
/// 进程级诊断快照：只记录优先级、工作集和当前线程优先级，
/// 用于判断休眠恢复或系统节流后是否发生变化，不包含任何用户数据。
/// </summary>
public static class ProcessDiagnostics
{
    public static string Describe()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            var priorityClass = process.PriorityClass.ToString();
            var workingSetMb = process.WorkingSet64 / (1024 * 1024);
            var threadPriority = Thread.CurrentThread.Priority.ToString();
            return $"priorityClass={priorityClass} workingSetMb={workingSetMb} threadPriority={threadPriority}";
        }
        catch (Exception exception)
        {
            return $"priorityClass=unknown error={exception.GetType().Name}";
        }
    }
}
