// Kills a process that is calling Preferences.Set on unpackaged Windows and shows what
// MAUI's UnpackagedPreferencesImplementation leaves behind and how the next start loads it.
//
// dotnet run             runs the whole repro (the "driver")
// "writer" / "reader"    are the child process modes the driver starts

using System.Diagnostics;
using System.Text.Json;
using Microsoft.Maui.Storage;

const int KeyCount = 200;
const int Iterations = 200;
const string ReadyLine = "READY";

string mode = args.Length > 0 ? args[0] : "driver";
return mode switch
{
    "writer" => RunWriter(),
    "reader" => RunReader(),
    _ => RunDriver(),
};

// The file UnpackagedPreferencesImplementation reads and writes.
static string PreferencesPath() =>
    Path.GetFullPath(Path.Combine(FileSystem.AppDataDirectory, "..", "Settings", "preferences.dat"));

static string KeyName(int i) => $"setting{i:D3}";

// Child: makes sure all settings exist, then keeps changing one of them, like an app
// that saves a setting now and then, until the driver kills it.
static int RunWriter()
{
    var prefs = Preferences.Default;
    string value = new string('x', 200);
    for (int i = 0; i < KeyCount; i++)
    {
        if (!prefs.ContainsKey(KeyName(i)))
            prefs.Set(KeyName(i), value);
    }

    Console.WriteLine(ReadyLine);
    Console.Out.Flush();

    long counter = 0;
    while (true)
        prefs.Set("counter", ++counter);
}

// Child: a fresh start of the app. Counts the settings MAUI loaded, then sets one value.
static int RunReader()
{
    var prefs = Preferences.Default;
    int found = 0;
    for (int i = 0; i < KeyCount; i++)
    {
        if (prefs.ContainsKey(KeyName(i)))
            found++;
    }
    Console.WriteLine($"loaded {found} of {KeyCount} settings, no exception");

    prefs.Set("afterRestart", 1);
    Console.WriteLine("Set(\"afterRestart\", 1) succeeded");
    return 0;
}

static int RunDriver()
{
    string logPath = Path.Combine(Path.GetTempPath(), "maui-preferences-kill-repro.log");
    using var log = new StreamWriter(logPath, append: false);
    void Log(string line)
    {
        Console.WriteLine(line);
        log.WriteLine(line);
        log.Flush();
    }

    string prefsPath = PreferencesPath();
    string settingsDir = Path.GetDirectoryName(prefsPath)!;
    string essentialsVersion = typeof(Preferences).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
        .FirstOrDefault()?.InformationalVersion ?? "unknown";
    Log($"Microsoft.Maui.Essentials {essentialsVersion}, .NET {Environment.Version}, {Environment.OSVersion}");
    Log($"preferences file: {prefsPath}");
    if (Directory.Exists(settingsDir))
        Directory.Delete(settingsDir, recursive: true);

    var random = new Random(12345);
    int valid = 0, empty = 0, truncated = 0, missing = 0;

    for (int iteration = 1; iteration <= Iterations; iteration++)
    {
        using (var writer = StartChild("writer"))
        {
            string? line = writer.StandardOutput.ReadLine();
            if (line != ReadyLine)
            {
                Log($"writer did not start: {line} {writer.StandardError.ReadToEnd()}");
                return 2;
            }
            if (iteration == 1 && !File.Exists(prefsPath))
            {
                Log("preferences.dat was not created: this process seems to have package identity, so MAUI used the packaged implementation. Run from a normal terminal.");
                writer.Kill(entireProcessTree: true);
                return 2;
            }

            Thread.Sleep(random.Next(0, 100));
            writer.Kill(entireProcessTree: true);
            writer.WaitForExit();
        }

        string state = Classify(prefsPath, out long length, out int keys);
        switch (state)
        {
            case "valid": valid++; break;
            case "empty": empty++; break;
            case "truncated": truncated++; break;
            default: missing++; break;
        }

        if (state == "valid")
        {
            if (iteration % 20 == 0)
                Log($"[{iteration,3}] killed mid-run: preferences.dat {length} bytes, valid JSON, {keys} keys (valid results are logged every 20th kill)");
            continue;
        }

        Log($"[{iteration,3}] killed mid-run: preferences.dat {length} bytes, {state.ToUpperInvariant()}");
        using (var reader = StartChild("reader"))
        {
            string output = reader.StandardOutput.ReadToEnd();
            string error = reader.StandardError.ReadToEnd();
            reader.WaitForExit();
            foreach (string outLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                Log($"      restart: {outLine}");
            if (error.Length > 0)
                Log($"      restart stderr: {error.Trim()}");
            Log($"      restart exit code {reader.ExitCode}");
        }
        Classify(prefsPath, out long afterLength, out int afterKeys);
        string others = string.Join(", ", Directory.GetFiles(settingsDir).Select(Path.GetFileName).Where(n => n != "preferences.dat"));
        Log($"      preferences.dat after that Set: {afterLength} bytes, {afterKeys} keys; other files in Settings: {(others.Length > 0 ? others : "none")}");
    }

    Log($"SUMMARY: {Iterations} kills: {valid} valid, {empty} empty (0 bytes), {truncated} truncated, {missing} missing");
    Log(empty + truncated > 0 ? "BUG REPRODUCED: settings were lost without an exception" : "not reproduced in this run");
    Log($"log: {logPath}");
    return 0;
}

static Process StartChild(string childMode)
{
    var info = new ProcessStartInfo(Environment.ProcessPath!, childMode)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    };
    return Process.Start(info)!;
}

static string Classify(string path, out long length, out int keys)
{
    length = 0;
    keys = 0;
    if (!File.Exists(path))
        return "missing";

    byte[] bytes = File.ReadAllBytes(path);
    length = bytes.Length;
    if (length == 0)
        return "empty";

    try
    {
        using var doc = JsonDocument.Parse(bytes);
        foreach (var shared in doc.RootElement.EnumerateObject())
            keys += shared.Value.EnumerateObject().Count();
        return "valid";
    }
    catch (JsonException)
    {
        return "truncated";
    }
}
