using SimpleFile.Core;

if (args.Length != 0 || !Console.IsInputRedirected) return 2;
try
{
    WriterModeGate.ProtectBackground();
    return await TransferSupervisor.RunAsync(background: true);
}
catch (Exception error)
{
    // Never log paths, descriptors or session credentials.
    Console.Error.WriteLine($"Transfer supervisor refused startup or adoption ({error.GetType().Name}).");
    return 3;
}
