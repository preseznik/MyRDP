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
    }
}
