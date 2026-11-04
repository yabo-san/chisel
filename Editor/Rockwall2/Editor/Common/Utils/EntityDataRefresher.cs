using Chisel;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Rockwall2.Editor.Common.Utils;

/// <summary>
/// Keeps the game's entity data (Data/entMETA.gff and friends, the files the inspector and the
/// compiler read) in step with the game build. The game only rewrites them when it is run with
/// -compile, so a mapper on a fresh or rebuilt game would otherwise see stale classes and
/// properties. When the game assemblies are newer than the metadata, or the metadata is missing,
/// this runs "<game> -compile -batch", which writes Data/ and exits without opening a window
/// (Engine/Utils/GameStartup.cs).
/// </summary>
public static class EntityDataRefresher
{
    public static string LastMessage = "";

    /// <summary>Regenerates the entity data if it is stale. Returns true when it was regenerated.</summary>
    public static bool EnsureFresh(bool force = false)
    {
        string exe = ConfigManager.currentConfig.GamePath;
        string eds = ConfigManager.currentConfig.GameEDF;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            LastMessage = "Entity data: no game executable configured, cannot refresh.";
            return false;
        }

        string gameDir = Path.GetDirectoryName(Path.GetFullPath(exe))!;
        string metaPath = File.Exists(eds)
            ? EntityDataIndex.Read(eds).MetadataPath
            : Path.Combine(gameDir, "Data", "entMETA.gff");

        if (!force && !IsStale(gameDir, eds, metaPath))
        {
            LastMessage = "Entity data: up to date.";
            return false;
        }

        DateTime before = File.Exists(metaPath) ? File.GetLastWriteTimeUtc(metaPath) : DateTime.MinValue;

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = "-compile -batch -nosplash",
            WorkingDirectory = gameDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["CHISEL_NO_FATAL_DIALOG"] = "1";

        try
        {
            using var process = Process.Start(psi);
            if (process == null)
            {
                LastMessage = "Entity data: could not start the game to regenerate it.";
                return false;
            }
            // The compile step is reflection only; a minute is generous.
            if (!process.WaitForExit(120_000))
            {
                try { process.Kill(); } catch { }
                LastMessage = "Entity data: the game did not finish -compile in time.";
                return false;
            }
        }
        catch (Exception e)
        {
            LastMessage = $"Entity data: refresh failed: {e.Message}";
            return false;
        }

        bool written = File.Exists(metaPath) && File.GetLastWriteTimeUtc(metaPath) > before;
        LastMessage = written
            ? $"Entity data: regenerated {metaPath}."
            : $"Entity data: the game ran -compile but {metaPath} was not written.";
        Console.WriteLine(LastMessage);
        return written;
    }

    static bool IsStale(string gameDir, string eds, string metaPath)
    {
        if (!File.Exists(eds) || !File.Exists(metaPath)) return true;

        DateTime meta = File.GetLastWriteTimeUtc(metaPath);
        var assemblies = Directory.EnumerateFiles(gameDir, "*.dll").Concat(Directory.EnumerateFiles(gameDir, "*.exe"));
        return assemblies.Any(a => File.GetLastWriteTimeUtc(a) > meta);
    }
}
