using MyRDP;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

internal static class WinRmTests
{
    internal static async Task Run(string temp, Action<bool, string> check)
    {
        const string address = "192.168.1.25", password = "Fixture + $ !";
        string host = new('B', 64), viewer = new('A', 64);
        var profile = new Server { Protocol = Protocol.ConsoleOnly, Host = address, Port = ShareTrust.Port, Name = "Office" };
        foreach (var target in new[] { address, "8.8.8.8", "pc:5985", "pc;echo", "https://pc", "127.0.0.1", "::1" })
        {
            try { WinRmSetup.Create(target, target != address, false, "", ""); throw new Exception(target); }
            catch (FormatException) { check(true, "WinRM rejects unsafe or ambiguous endpoint " + target); }
        }
        try { WinRmSetup.Create(address, true, false, "", ""); throw new Exception("Missing Windows account"); }
        catch (FormatException) { check(true, "WinRM IP targets require explicit Windows credentials"); }
        var setup = WinRmSetup.Create(address, true, false, @"OFFICE\user", password);
        string paired = "paired|" + address + "|" + host + "|view";
        var peer = setup.Verify(profile, null, paired);
        peer.Save(temp, profile);
        check(LanPeer.Read(temp, profile) == peer && peer.ViewOnly && peer.HostPin == host && peer.WinRmHost == address,
            "WinRM saves a pinned view-only console and its update endpoint");
        foreach (string invalid in new[] { paired.Replace(address, "10.1.1.1"), paired.Replace(host, viewer),
            paired.Replace("view", "control"), paired + "|extra", "desktop", "timeout", "RAW " + password })
        {
            try { setup.Verify(profile, host, invalid); throw new Exception("Untrusted reply"); }
            catch (InvalidOperationException ex) { check(!ex.Message.Contains(password), "WinRM rejects unverified result without echoing remote text"); }
        }
        string[] args = [ConsoleSetup.Install, Guid.NewGuid().ToString("N"), address, viewer, "view", host, "S-1-5-18"];
        var request = new ConsoleSetup(args);
        check(request.Accepts(host, null) && request.Accepts(host, viewer) && !request.Accepts(viewer, viewer) &&
            !request.Accepts(host, host), "Companion requires the expected host and refuses to replace another viewer");
        foreach (int i in new[] { 1, 2, 3, 4, 5 })
        {
            var changed = args.ToArray();
            changed[i] += " extra";
            try { _ = new ConsoleSetup(changed); throw new Exception("Untrusted setup arguments"); }
            catch (InvalidDataException) { check(true, "Companion rejects invalid setup field " + i); }
        }

        string package = Path.Combine(temp, "fixture file.exe");
        File.WriteAllText(package, "inert local fixture");
        string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(package)));
        foreach (string scenario in new[] { "https", "kerberos", "hash", "owner" })
        {
            var start = WinRmSetup.PowerShell();
            var script = start.ArgumentList[^1];
            check(!script.Contains("Skip") && !script.Contains("TrustedHosts") && !script.Contains("mstsc") && !script.Contains("CredSSP"),
                "No WinRM security overrides or RDP fallback");
            script = script.Replace("New-PSSession @options", "Open-Fixture @options")
                .Replace("Invoke-Command", "Invoke-Fixture").Replace("Remove-PSSession", "Close-Fixture")
                .Replace("Copy-Item", "Copy-Fixture").Replace("New-Object -ComObject Schedule.Service", "New-FixtureTask")
                .Replace("Get-CimInstance Win32_ComputerSystem -Property UserName", "Get-FixtureOwner")
                .Replace("[Environment]::GetFolderPath('LocalApplicationData')", "$env:FIXTURE")
                .Replace("if ($address -notin $local)", "if ($address -ne '192.168.1.25')");
            if (script.Contains("New-PSSession ") || script.Contains("Schedule.Service") || script.Contains("Invoke-Command"))
                throw new Exception("Live boundary in WinRM fixture");
            start.ArgumentList[^1] = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "WinRmFixture.ps1")) + "\n" + script;
            start.Environment["CASE"] = scenario;
            start.Environment["FIXTURE"] = temp;
            bool https = scenario != "kerberos";
            var input = JsonSerializer.Serialize(new {
                Server = https ? address : "office.invalid", Https = https, Address = address, Viewer = viewer,
                User = https ? @"OFFICE\user" : "", Secret = https ? WinRmSetup.Protect(password) : "",
                Package = package, Hash = scenario == "hash" ? viewer : hash, Expected = "-", Mode = "view"
            });
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteLineAsync(input);
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            string result = (await output).Trim().ReplaceLineEndings("\n");
            string expected = scenario switch { "owner" => "owner", "hash" => "copy", _ => "unregistered\n" + paired };
            bool clean = !Directory.EnumerateDirectories(temp, "Setup-*", SearchOption.AllDirectories).Any();
            bool passed = process.ExitCode == 0 && result == expected && clean;
            check(passed, "WinRM script fixture " + scenario + (passed ? "" : $" failed exit {process.ExitCode}, clean {clean}, {result} {await error}"));
        }

        var rdp = new Server { Host = address, Name = "office.invalid" };
        var dns = WinRmSetup.Create(rdp.Name, false, false, "", "");
        foreach (var target in new[] { profile, rdp with { Gateway = "gateway.invalid" }, rdp with { Host = "192.168.1.26" },
            rdp with { Host = "other.invalid" } })
        {
            try { dns.Tool(WinRmAction.Updates, target, address, false); throw new Exception("Unrelated target accepted"); }
            catch (InvalidOperationException) { check(true, "WinRM tools reject a different computer, gateway or protocol"); }
        }
        foreach (var (scenario, action, events, errorExpected) in new[] {
            ("kerberos", WinRmAction.PowerShell, "#enter", false),
            ("https", WinRmAction.PowerShell, "#enter", false),
            ("cancel", WinRmAction.PowerShell, "", true),
            ("mismatch", WinRmAction.Restart, "#close", true),
            ("wrong", WinRmAction.Restart, "#confirm #close", false),
            ("restart", WinRmAction.Restart, "#confirm #restart #close", false),
            ("none", WinRmAction.Updates, "#ScanForUpdates #close", false),
            ("decline", WinRmAction.Updates, "#ScanForUpdates #review #close", false),
            ("download", WinRmAction.Updates, "#ScanForUpdates #review #DownloadUpdates #close", true),
            ("2016", WinRmAction.Updates, "#ScanForUpdates #review #DownloadUpdates #InstallUpdates #close", false),
            ("modern", WinRmAction.Updates, "#ScanForUpdates #review #InstallUpdates #close", false)
        })
        {
            bool https = scenario is "https" or "cancel";
            var start = (https ? setup : dns).Tool(action, rdp, address, https);
            string script = start.ArgumentList[^1];
            if (start.CreateNoWindow || start.RedirectStandardInput || start.UseShellExecute ||
                start.ArgumentList.Contains("-NoExit") != (action == WinRmAction.PowerShell) ||
                script.Contains(address) || script.Contains(rdp.Name) || script.Contains("TrustedHosts") ||
                script.Contains("Skip") || start.Environment.ContainsKey("MYRDP_AGENT_KEY")) throw new Exception("Unsafe WinRM launch");
            script = script.Replace("New-PSSession @options", "Open-Fixture @options")
                .Replace("Enter-PSSession", "Enter-Fixture").Replace("Remove-PSSession", "Close-Fixture")
                .Replace("Get-Credential", "Prompt-Fixture").Replace("Read-Host", "Read-Fixture")
                .Replace("Get-NetIPAddress", "Get-FixtureAddress").Replace("Invoke-Command", "Invoke-Fixture")
                .Replace("Get-CimClass", "Get-FixtureClass").Replace("New-CimInstance", "New-FixtureInstance")
                .Replace("Invoke-CimMethod", "Invoke-FixtureMethod").Replace("Restart-Computer", "Restart-Fixture");
            if (script.Contains("New-PSSession ") || script.Contains("Invoke-Command") ||
                script.Contains("Restart-Computer") || script.Contains("Invoke-CimMethod")) throw new Exception("Live boundary in WinRM tools fixture");
            start.ArgumentList[^1] = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "WinRmToolsFixture.ps1")) + "\n" + script;
            start.ArgumentList.Remove("-NoExit");
            start.ArgumentList.Insert(1, "-NonInteractive");
            start.CreateNoWindow = start.RedirectStandardOutput = start.RedirectStandardError = true;
            start.Environment["CASE"] = scenario;
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            string result = (await output).ReplaceLineEndings("\n");
            string actual = string.Join(" ", result.Split('\n').Where(line => line.StartsWith('#')));
            bool passed = process.ExitCode == (errorExpected ? 1 : 0) && actual == events &&
                (!events.Contains("#review") || result.Contains("Fixture KB1") && result.Contains("Fixture KB2"));
            check(passed, "WinRM tools " + scenario + (passed ? "" : $" failed exit {process.ExitCode}, {result} {await error}"));
        }
    }
}
