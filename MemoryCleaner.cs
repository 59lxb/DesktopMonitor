using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace DesktopMonitor;

static class MemoryCleaner
{
    public static int Trim()
    {
        using var current = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        int count = 0;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.SessionId == current.SessionId && TryTrim(process.Id, identity.User))
                        count++;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // 枚举后进程可能已退出，或当前用户没有访问权限。
                    continue;
                }
            }
        }
        return count;
    }

    static bool TryTrim(int pid, SecurityIdentifier? user)
    {
        // 仅申请查询进程和调整工作集所需的权限，避免跨用户回收内存。
        const uint queryLimitedInformation = 0x1000;
        const uint setQuota = 0x0100;
        const uint tokenQuery = 0x0008;
        using var process = OpenProcess(queryLimitedInformation | setQuota, false, pid);
        if (process.IsInvalid || !OpenProcessToken(process, tokenQuery, out var token)) return false;
        using (token)
        using (var owner = new WindowsIdentity(token.DangerousGetHandle()))
        {
            return user != null && owner.User is { } sid && sid.Equals(user) && EmptyWorkingSet(process);
        }
    }

    [DllImport("kernel32.dll")]
    static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    [DllImport("advapi32.dll")]
    static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("psapi.dll")]
    static extern bool EmptyWorkingSet(SafeProcessHandle process);
}
