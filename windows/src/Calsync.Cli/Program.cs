using System.Security.Cryptography;
using Calsync.Core;

// calsync-cli -Once [-Json]: see CommandLine.Usage.
CliOptions options;
try
{
    options = CommandLine.Parse(args);
}
catch (CliUsageException e)
{
    Console.Error.WriteLine(e.Message);
    Console.Error.WriteLine();
    Console.Error.WriteLine(CommandLine.Usage);
    return ExitCodes.Usage;
}

var files = new AppFiles(
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Calsync"));
var controller = files.MakeController(
    data => ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser),
    data => ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser),
    new HttpClientTransport(), Environment.MachineName, saveSettings: false);
return await CommandLine.RunAsync(controller, options, Console.Out, Console.Error);
