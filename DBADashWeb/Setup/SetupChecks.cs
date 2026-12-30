using DBADash;
using DBADashWeb.Security;
using Microsoft.Data.SqlClient;
using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;

namespace DBADashWeb.Setup;

/// <summary>DBADashWeb.exe --check: looks for what would stop the web app from working, and says how to put it right.  Changes nothing.</summary>
public static class SetupChecks
{
    public static async Task<int> RunAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("The checks are only for Windows.");
            return 1;
        }
        var results = await CheckAsync(SetupHost.ReadSettings(AppContext.BaseDirectory), new SetupServer());
        foreach (var result in results)
        {
            Console.WriteLine($"{result.Result switch { StepResult.Done => "OK     ", StepResult.Warning => "WARNING", _ => "FAILED " }} {result.Name}{(result.Detail == null ? null : ": " + result.Detail)}");
            if (result.Sql != null) Console.WriteLine(Environment.NewLine + result.Sql + Environment.NewLine);
        }
        return results.Any(r => r.Result == StepResult.Failed) ? 1 : 0;
    }

    [SupportedOSPlatform("windows")]
    internal static async Task<IReadOnlyList<SetupStep>> CheckAsync(IConfiguration settings, ISetupServer server)
    {
        var results = new List<SetupStep>();
        void Add(string name, StepResult result, string? detail = null, string? sql = null) => results.Add(new SetupStep(name, result, detail, sql));

        var answers = SetupAnswers.From(settings);
        var service = server.Service();
        Add("Windows service", service is { IsRunning: true } ? StepResult.Done : service == null ? StepResult.Failed : StepResult.Warning,
            service == null ? "It isn't installed.  Run DBADashWeb.exe --setup." : $"{SetupAnswers.ServiceName} runs as {service.Account}{(service.IsRunning ? null : ", and is stopped")}");

        var signIn = settings.GetSection(SignInOptions.Section).Get<SignInOptions>() ?? new SignInOptions();
        // Has a default in appsettings.json
        if (signIn.OpenIdConnect.UserNameClaim.Length == 0) signIn.OpenIdConnect.UserNameClaim = "preferred_username";
        var problems = (new SignInOptionsValidator().Validate(null, signIn).Failures ?? [])
            .Concat(new AccessOptionsValidator().Validate(null, settings.GetSection(AccessOptions.Section).Get<AccessOptions>() ?? new AccessOptions()).Failures ?? []).ToList();
        if (answers.AddressProblem() is { } addressProblem) problems.Add(addressProblem);
        Add("Settings", problems.Count == 0 ? StepResult.Done : StepResult.Failed, problems.Count == 0 ? null : string.Join("  ", problems));

        if (signIn.IsWindows)
        {
            if (signIn.KerberosOnly && server.ComputerAccount() == null) Add("Kerberos", StepResult.Failed, "KerberosOnly is set, but this computer isn't in a domain, so nobody can sign in");
            foreach (var administrator in answers.Administrators)
            {
                var name = $"Administrators: {administrator.Name}";
                try
                {
                    var found = WindowsAccounts.Find(administrator.Name);
                    if (found == null) Add(name, StepResult.Failed, "Windows doesn't have this account");
                    else if (found.IsGroup != administrator.IsGroup) Add(name, StepResult.Failed, found.IsGroup ? "It is a group, so it should be in Groups" : "It is a user, so it should be in Users");
                    else Add(name, StepResult.Done);
                }
                catch (Win32Exception ex)
                {
                    Add(name, StepResult.Warning, "Windows couldn't look it up: " + ex.Message);
                }
            }
        }

        if (answers.AddressProblem() == null) Certificate(Hosting.ReadAddress(answers.Address));
        await RepositoryAsync();

        if (server.CanChangeFolder() is { Count: > 0 } others)
        {
            Add("Folder", StepResult.Warning, $"{string.Join(" and ", others)} can change files in {server.Folder}, so could change what the web app does.  Run setup again to only let administrators change it.");
        }
        if (server.CanReplaceFolder() is { } replaceable) Add("Folder it is in", StepResult.Warning, SetupRun.Replaceable(replaceable));
        return results;

        void Certificate(Uri address)
        {
            const string name = "Certificate";
            if (answers.Certificate.Length == 0)
            {
                Add(name, StepResult.Warning, "It is self-signed, so browsers warn about it on computers that haven't been set to trust it");
                return;
            }
            try
            {
                using var certificate = HttpsCertificate.NormalizeThumbprint(answers.Certificate) is { Length: 40 } thumbprint && thumbprint.All(char.IsAsciiHexDigit)
                    ? HttpsCertificate.LoadFromLocalMachineStore(thumbprint) : HttpsCertificate.FindInStore(answers.Certificate, DateTimeOffset.UtcNow);
                if (certificate == null) Add(name, StepResult.Failed, $"There is no certificate for {answers.Certificate} in the Personal certificate store that can be used for HTTPS");
                else if (!HttpsCertificate.HostMatches(certificate, address.IdnHost)) Add(name, StepResult.Warning, $"It isn't for {address.IdnHost}, so browsers will warn about it");
                else Add(name, certificate.NotAfter < DateTime.Now.AddDays(30) ? StepResult.Warning : StepResult.Done, $"Expires {certificate.NotAfter:yyyy-MM-dd}");
            }
            catch (InvalidOperationException ex)
            {
                Add(name, StepResult.Failed, ex.Message);
            }
        }

        async Task RepositoryAsync()
        {
            const string name = "Repository";
            if (answers.RepositoryProblem() is { } problem)
            {
                Add(name, StepResult.Failed, problem);
                return;
            }
            try
            {
                var info = await SetupRepository.TestAsync(answers.ConnectionString());
                if (!info.IsReady)
                {
                    Add(name, StepResult.Failed, RepositoryInfo.NotReady);
                    return;
                }
                if (info.VersionProblem is { } different) Add("Version", StepResult.Warning, $"{different.Text} {different.Command}".TrimEnd());
                else if (info.Version != null) Add("Version", StepResult.Done, $"The web app and the repository are both {info.Version.Version.ToString(2)}");
                if (answers.IsSqlLogin)
                {
                    if (info.IsOwner) Add(name, StepResult.Warning, $"{answers.SqlUser} is an owner of the repository or an administrator of its server.  A login that is only in the WebApp role is safer.");
                    else if (info.CanUseWeb) Add(name, StepResult.Done);
                    else Add(name, StepResult.Failed, "The login isn't in the WebApp role.  Run this in the repository:", SetupRepository.GrantToUser(info.UserName));
                    return;
                }
                if (service == null)
                {
                    Add(name, StepResult.Done, $"{server.UserName} can connect");
                    return;
                }
                var login = SetupRepository.LoginFor(service.Account, SetupRepository.IsThisComputer(answers.Server, info.MachineName), server.ComputerAccount());
                if (login == null) Add(name, StepResult.Failed, "This computer isn't in a domain, so the service can't sign in to SQL Server on another computer with Windows.  Use a SQL login.");
                else if (await SetupRepository.HasRoleAsync(answers.ConnectionString(), login)) Add(name, StepResult.Done, $"{login} is in the WebApp role");
                else Add(name, StepResult.Warning, $"{login} isn't in the WebApp role, or {server.UserName} can't see that it is.  To add it, run this on the repository's server:", SetupRepository.GrantToWindowsLogin(answers.Database, login));
            }
            catch (SqlException ex)
            {
                Add(name, answers.IsSqlLogin ? StepResult.Failed : StepResult.Warning, $"{(answers.IsSqlLogin ? answers.SqlUser : server.UserName)} can't connect.  {SetupRepository.Explain(ex)}");
            }
        }
    }
}
