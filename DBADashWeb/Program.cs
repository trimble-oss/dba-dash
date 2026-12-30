using DBADash;
using DBADashWeb;

if (args is ["--encrypt"])
{
    // Typed or piped in rather than given as an argument, which would stay in the command history
    Console.Error.WriteLine("Value to encrypt for this computer:");
    Console.WriteLine((Console.ReadLine() ?? string.Empty).ToMachineProtectedConfigValue());
    return 0;
}

// Settings, logs and static files are next to the program, wherever it is started from (a Windows service starts in System32)
Directory.SetCurrentDirectory(AppContext.BaseDirectory);
return await WebHost.RunAsync(args);
