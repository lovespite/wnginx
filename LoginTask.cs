using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace Wnginx;

internal sealed class LoginTask(string directory, string instance, string? newsDirectory)
{
    private readonly string _name = $"Wnginx-{instance}";
    private readonly Lock _gate = new();
    private bool _enabled;
    private long _expires;

    public bool Enabled
    {
        get
        {
            lock (_gate)
            {
                if (Environment.TickCount64 >= _expires)
                {
                    _enabled = Run("/Query", "/TN", _name).Code == 0;
                    _expires = Environment.TickCount64 + 30000;
                }
                return _enabled;
            }
        }
    }

    public void Set(bool enabled)
    {
        lock (_gate)
        {
            var xml = Path.Join(directory, $"{Guid.NewGuid():N}.xml");
            try
            {
                (int Code, string Error) result;
                if (enabled)
                {
                    File.WriteAllText(xml, BuildXml(), Encoding.Unicode);
                    result = Run("/Create", "/TN", _name, "/XML", xml, "/F");
                }
                else result = Run("/Delete", "/TN", _name, "/F");
                _expires = 0;
                if (result.Code != 0)
                    throw new InvalidOperationException($"任务计划程序操作失败 ({result.Code})。请检查当前用户的任务权限。{result.Error}");
                _enabled = enabled;
                _expires = Environment.TickCount64 + 30000;
            }
            finally { File.Delete(xml); }
        }
    }

    // Use the current user's interactive token. No password, shell, elevation or service account.
    internal string BuildXml()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定程序路径。");
        if (Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请先从固定目录运行 Wnginx.exe，然后再创建登录任务。");
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User!.Value;
        static string QuotePath(string path) => "\"" + (path.EndsWith('\\') ? path + "\\" : path) + "\"";
        var arguments = "--login --data " + QuotePath(directory);
        if (newsDirectory != null) arguments += " --news-dir " + QuotePath(newsDirectory);
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{sid}</UserId></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{sid}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
              </Settings>
              <Actions Context="Author"><Exec>
                <Command>{SecurityElement.Escape(exe)}</Command>
                <Arguments>{SecurityElement.Escape(arguments)}</Arguments>
                <WorkingDirectory>{SecurityElement.Escape(AppContext.BaseDirectory)}</WorkingDirectory>
              </Exec></Actions>
            </Task>
            """;
    }

    private static (int Code, string Error) Run(params string[] args)
    {
        var start = new ProcessStartInfo(Path.Join(Environment.SystemDirectory, "schtasks.exe"))
        {
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法运行 schtasks.exe。");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(10000))
        {
            process.Kill();
            throw new TimeoutException("任务计划程序未响应。");
        }
        Task.WaitAll(output, error);
        return (process.ExitCode, error.Result.Trim());
    }
}
