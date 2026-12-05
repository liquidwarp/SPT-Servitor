using System.Diagnostics;
using Microsoft.Win32;

namespace Servitor.Core;

public static class SevenZip
{
    public static string FindExecutable()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = machine.OpenSubKey(@"SOFTWARE\7-Zip");
                if (key?.GetValue("Path") is string directory && Path.IsPathFullyQualified(directory))
                {
                    var executable = Path.Combine(directory, "7z.exe");
                    if (File.Exists(executable)) return executable;
                }
            }
            foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            {
                var executable = Path.Combine(Environment.GetFolderPath(folder), "7-Zip", "7z.exe");
                if (Path.IsPathFullyQualified(executable) && File.Exists(executable)) return executable;
            }
        }
        throw new FileNotFoundException("Servitor requires 7-Zip. Install 7-Zip for Windows and restart Servitor.");
    }

    internal static void Extract(string archive, string staging, IReadOnlyList<(string Name, string Target, long Size)> entries)
    {
        var list = Path.Combine(staging, "selected.txt");
        // Quotes preserve leading spaces in 7-Zip's UTF-8 list-file syntax.
        File.WriteAllLines(list, entries.Select(entry => $"\"{entry.Name}\""));
        var start = new ProcessStartInfo(FindExecutable())
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = staging,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "x", "-t7z", "-so", "-spd", "-scsUTF-8", "-i@" + list, "--", archive })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var errors = process.StandardError.ReadToEndAsync();
        using var data = process.StandardOutput.BaseStream;
        bool incomplete = false;
        try
        {
            // -so concatenates the selected files in archive order. Only Servitor opens destination paths.
            var buffer = new byte[128 * 1024];
            foreach (var (_, target, size) in entries)
            {
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                for (long remaining = size; remaining > 0;)
                {
                    int count = (int)Math.Min(buffer.Length, remaining);
                    data.ReadExactly(buffer, 0, count);
                    output.Write(buffer, 0, count);
                    remaining -= count;
                }
            }
            if (data.ReadByte() != -1) throw new InvalidDataException("7-Zip returned more data than the selected files contain.");
        }
        catch (EndOfStreamException)
        {
            incomplete = true;
        }
        finally
        {
            data.Close();
            process.WaitForExit();
        }
        if (process.ExitCode != 0)
            throw new InvalidDataException($"7-Zip extraction failed (exit {process.ExitCode}). {errors.GetAwaiter().GetResult().Trim()}");
        if (incomplete) throw new InvalidDataException("7-Zip returned incomplete data for the selected files.");
    }
}
