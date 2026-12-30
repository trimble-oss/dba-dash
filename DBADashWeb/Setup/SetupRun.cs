using DBADashWeb.Security;
using Microsoft.Data.SqlClient;
using System.ComponentModel;
using System.Security.Principal;

namespace DBADashWeb.Setup;

public enum StepResult { Working, Done, Warning, Failed }

/// <summary>Something setup did, or couldn't</summary>
/// <param name="Sql">For someone else to run, where whoever runs setup can't</param>
public sealed record SetupStep(string Name, StepResult Result, string? Detail = null, string? Sql = null);

/// <summary>
/// Puts the answers into effect.  A step that fails doesn't undo the ones before it: everything can be done again, so it is put right by
/// correcting what was wrong and running it again.
/// </summary>
public sealed class SetupRun(ISetupServer server, ILogger<SetupRun> logger)
{
    internal static string Replaceable(ReplaceableFolder replaceable) =>
        $"{string.Join(" and ", replaceable.By)} can rename or delete {replaceable.Folder}, so could put other files in its place.  Move the web app to a folder that only administrators can change, such as C:\\Program Files\\DBADashWeb, and run setup from there.";

    /// <param name="info">What the test of the connection found, or null if whoever runs setup can't connect</param>
    /// <param name="report">Told as each step starts and finishes</param>
    /// <returns>Whether the web app is running</returns>
    public async Task<bool> RunAsync(SetupAnswers answers, RepositoryInfo? info, Action<SetupStep> report, CancellationToken token = default)
    {
        var address = Hosting.ReadAddress(answers.Address);
        var account = answers.ServiceAccount;

        // Before anything is run from it
        if (server.CanChangeFolder() is { Count: > 0 } others && !await DoAsync("Program files", () =>
            {
                server.ProtectFolder();
                return $"{string.Join(" and ", others)} could change them, and now can't.  If someone might have already, extract the release again.";
            })) return false;
        if (server.CanReplaceFolder() is { } replaceable) report(new SetupStep("Program folder", StepResult.Warning, Replaceable(replaceable)));

        // Before the rest, as Windows doesn't know the service's own account until there is a service
        if (!await DoAsync("Windows service", () =>
            {
                server.InstallService(account);
                return $"{SetupAnswers.ServiceName} runs as {account}";
            })) return false;
        if (!await DoAsync("Folders", () =>
            {
                server.AllowFolders(account, answers.CertificateFolder);
                return null;
            })) return false;
        if (!await DoAsync("Settings", () =>
            {
                SettingsFile.Save(server.Folder, answers, path => server.ProtectFile(path, account));
                return $"In {SettingsFile.Name}, which only administrators and the service can read";
            })) return false;
        if (answers.Certificate.Length > 0) Certificate(address.IdnHost);
        await RepositoryAsync();
        await FirstAccessAsync();
        if (answers.OpenFirewall && !address.IsLoopback)
        {
            await DoAsync("Windows Firewall", () =>
            {
                server.OpenFirewall(address.Port);
                return $"Allows port {address.Port} on domain and private networks";
            });
        }
        return await StartAsync();

        void Certificate(string host)
        {
            const string name = "Certificate";
            var choice = server.Certificates().FirstOrDefault(c => c.Setting(host) == answers.Certificate || c.Thumbprint == answers.Certificate);
            try
            {
                if (choice != null && server.AllowPrivateKey(choice.Certificate, account))
                {
                    report(new SetupStep(name, StepResult.Done, "The service can use its private key"));
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The service can't be given the certificate's private key");
            }
            report(new SetupStep(name, StepResult.Warning, $"Give {account} permission to read the certificate's private key: in the computer's Certificates console, right-click the certificate and choose All Tasks > Manage Private Keys."));
        }

        async Task RepositoryAsync()
        {
            const string name = "Access to the repository";
            report(new SetupStep(name, StepResult.Working));
            string? sql = null;
            try
            {
                if (answers.IsSqlLogin)
                {
                    if (info == null)
                    {
                        report(new SetupStep(name, StepResult.Warning, "The connection hasn't been tested.  The login needs to be in the WebApp role in the repository."));
                        return;
                    }
                    if (info.IsOwner)
                    {
                        report(new SetupStep(name, StepResult.Warning, $"{answers.SqlUser} is an owner of the repository or an administrator of its server, which the web app doesn't need.  A login that is only in the WebApp role is safer."));
                        return;
                    }
                    if (!info.CanUseWeb)
                    {
                        sql = SetupRepository.GrantToUser(info.UserName);
                        report(new SetupStep(name, StepResult.Warning, "Have someone who looks after the repository run this in it:", sql));
                        return;
                    }
                    report(new SetupStep(name, StepResult.Done, $"{answers.SqlUser} is in the WebApp role"));
                }
                else
                {
                    var login = SetupRepository.LoginFor(account, SetupRepository.IsThisComputer(answers.Server, info?.MachineName), server.ComputerAccount());
                    if (login == null)
                    {
                        report(new SetupStep(name, StepResult.Failed, "This computer isn't in a domain, so its services can't sign in to SQL Server on another computer with Windows.  Go back and use a SQL login."));
                        return;
                    }
                    sql = SetupRepository.GrantToWindowsLogin(answers.Database.Trim(), login);
                    if (info == null)
                    {
                        report(new SetupStep(name, StepResult.Warning, "Have someone who looks after the repository run this on its server:", sql));
                        return;
                    }
                    if (!await SetupRepository.HasRoleAsync(answers.ConnectionString(), login, token)) await SetupRepository.RunAsync(answers.ConnectionString(), sql, token);
                    report(new SetupStep(name, StepResult.Done, $"{login} is in the WebApp role"));
                }
            }
            catch (SqlException ex)
            {
                logger.LogWarning(ex, "The web app can't be given access to the repository");
                report(new SetupStep(name, StepResult.Warning, SetupRepository.Explain(ex) + "  Have someone who looks after the repository run this on its server:", sql));
            }
        }

        async Task FirstAccessAsync()
        {
            if (answers.FirstAccess.Count == 0) return;
            const string name = "First access profile";
            if (info == null)
            {
                report(new SetupStep(name, StepResult.Warning, "Not added, as you can't connect to the repository.  Add it on the Access page instead."));
                return;
            }
            try
            {
                report(await SetupRepository.AddFirstAccessAsync(answers.ConnectionString(), answers.FirstAccess, server.UserName, token)
                    ? new SetupStep(name, StepResult.Done, $"{string.Join(", ", answers.FirstAccess.Select(m => m.Name))}: {PermissionLevel.For(PermissionLevel.Lowest).Name}, all instances")
                    : new SetupStep(name, StepResult.Warning, "Not added, as access has been set up already.  Change it on the Access page."));
            }
            catch (SqlException ex)
            {
                logger.LogWarning(ex, "The first access profile can't be added");
                report(new SetupStep(name, StepResult.Warning, "Not added.  Add it on the Access page instead.  " + SetupRepository.Explain(ex)));
            }
        }

        async Task<bool> StartAsync()
        {
            const string name = "Start the web app";
            var started = await DoAsync(name, () =>
            {
                server.RestartService();
                return null;
            }, StepResult.Working);
            if (!started) return false;
            var problem = await server.WaitForAnswerAsync(address.Port, token);
            report(problem == null ? new SetupStep(name, StepResult.Done, "It is running") : new SetupStep(name, StepResult.Failed, problem));
            return problem == null;
        }

        async Task<bool> DoAsync(string name, Func<string?> action, StepResult done = StepResult.Done)
        {
            report(new SetupStep(name, StepResult.Working));
            try
            {
                report(new SetupStep(name, done, await Task.Run(action, token)));
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Setup failed: {Step}", name);
                report(new SetupStep(name, StepResult.Failed, Explain(ex)));
                return false;
            }
        }

        string Explain(Exception exception) => exception switch
        {
            IdentityNotMappedException => $"Windows doesn't have an account called {account}.",
            InvalidOperationException { InnerException: Win32Exception { NativeErrorCode: 1069 } } => $"Windows couldn't start the service as {account}.  Open Services, and enter the account again on the Log On tab of {SetupAnswers.ServiceName}'s properties.",
            InvalidOperationException { InnerException: { } inner } => $"{exception.Message}  {inner.Message}",
            _ => exception.Message
        };
    }
}
