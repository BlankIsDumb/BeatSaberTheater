using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using BeatSaberTheater.Util;
using BeatSaberTheater.Video.Config;
using Newtonsoft.Json;

namespace BeatSaberTheater.Video.Selection;

internal sealed class LayerResult
{
    public VideoConfig? Config;
    public ConfigKind Kind;
    public string? SourceDir;
    public string? ConfigFile;
    public bool ReadFailed;
}

internal static class LayerReader
{
    // skipUserLayer reads what Trash would reveal: the map's own mapper, playlist or bundled layer.
    // mapConfigNames (library scan only): the config file names a listing of mapDir found, or null to probe mapDir.
    public static LayerResult Read(VideoLoader loader, bool authoring, string? mapDir, string? bindingDir,
        BeatmapLevel? level, BeatmapLevel? playlistWrapper, bool quiet, bool skipUserLayer = false,
        IReadOnlyCollection<string>? mapConfigNames = null)
    {
        var result = new LayerResult();
        VideoConfig? layer = null;
        var kind = ConfigKind.None;
        string? file = null;
        var sourceDir = bindingDir;
        if (authoring)
        {
            if (mapDir != null)
            {
                sourceDir = mapDir;
                layer = ReadFile(mapDir, mapConfigNames);
                kind = ConfigKind.Authoring;
            }
        }
        else if (level != null && bindingDir != null)
        {
            if (!skipUserLayer) layer = ReadFile(bindingDir);
            kind = ConfigKind.User;
            if (layer == null && mapDir != null)
            {
                layer = ReadFile(mapDir, mapConfigNames);
                kind = ConfigKind.Mapper;
                sourceDir = mapDir;
            }

            if (layer == null)
            {
                file = null;
                sourceDir = bindingDir;
                if (InstalledMods.BeatSaberPlaylistsLib && playlistWrapper != null &&
                    playlistWrapper.TryGetPlaylistLevelConfig(out layer))
                {
                    kind = ConfigKind.Playlist;
                }
                else
                {
                    layer = loader.GetConfigFromBundledConfigs(level);
                    kind = ConfigKind.Bundled;
                }
            }
        }

        if (layer != null)
        {
            result.Config = JsonConvert.DeserializeObject<VideoConfig>(JsonConvert.SerializeObject(layer))!;
            result.Kind = kind;
            result.SourceDir = sourceDir;
            result.ConfigFile = file;
        }

        return result;

        VideoConfig? ReadFile(string dir, IReadOnlyCollection<string>? listed = null)
        {
            if (listed != null)
            {
                // The same priority as GetConfigPath: the legacy name wins.
                if (Contains(listed, VideoLoader.LEGACY_CONFIG_FILENAME))
                    file = Path.Combine(dir, VideoLoader.LEGACY_CONFIG_FILENAME);
                else if (Contains(listed, VideoLoader.CONFIG_FILENAME))
                    file = Path.Combine(dir, VideoLoader.CONFIG_FILENAME);
                else
                {
                    file = null;
                    return null;
                }

                var listedConfig = loader.LoadConfig(file, quiet, out var listedFailed);
                result.ReadFailed |= listedFailed;
                return listedConfig;
            }

            try
            {
                file = VideoLoader.GetConfigPath(dir, strict: quiet);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
            {
                // Keep the effective fallback, but mark the scan incomplete if legacy presence was unknown.
                result.ReadFailed = true;
                file = VideoLoader.GetConfigPath(dir);
            }
            var config = loader.LoadConfig(file, quiet, out var failed);
            result.ReadFailed |= failed;
            return config;
        }
    }

    private static bool Contains(IReadOnlyCollection<string> names, string name)
    {
        foreach (var candidate in names)
            if (string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
