using CodexAccountSwitcher.Core;

if (args.FirstOrDefault() == "app-server") { await RpcFixture.RunAsync(); return 0; }
if (args.FirstOrDefault() == "portable") {
    await LiveTaskChecks.RunAsync();
    await AntigravityBridgeChecks.RunAsync();
    if (await QuotaNetworkChecks.RunAsync() != 0 || await PlanChecks.RunAsync() != 0 || AccountExportChecks.Run() != 0) return 1;
    return await NativeAuthorizationChecks.RunAsync(null);
}
if (!OperatingSystem.IsMacOS()) { Console.Error.WriteLine("Mac 存储和会话检查必须在 macOS 上运行。"); return 1; }
// /var -> /private/var is an OS alias; test the same resolved paths as the bridge.
Environment.SetEnvironmentVariable("TMPDIR", "/private/tmp");
if (args.FirstOrDefault() == "host" && args.Length == 2) {
    if (await GuardedChecks.RunAsync(Path.GetFullPath(args[1])) != 0) return 1;
    return await NativeAuthorizationChecks.RunAsync(Path.GetFullPath(args[1]));
}
await AntigravityNetworkChecks.RunAsync();
await AntigravityCliInstallerChecks.RunAsync();
await AntigravityManagerChecks.RunAsync();
await AntigravityDesktopChecks.RunAsync();
if (await SubscriptionChecks.RunAsync() != 0 || await ResetCreditsChecks.RunAsync() != 0) return 1;
await SwitchPresentationChecks.RunAsync();
return MacStorageChecks.Run();
