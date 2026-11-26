using BeatSaberTheater.Util;
using SongCore.Data;

namespace BeatSaberTheater.Video.Selection;

internal static class SuggestionGate
{
    public static bool IsBlocked(bool isWipLevel, SongData? songData, SongData.DifficultyData? diffData)
    {
        // A missing suggestion is deliberate if another difficulty has one. WIP maps always need one.
        return diffData?.HasTheater() == false && (isWipLevel || songData?.HasTheaterInAnyDifficulty() == true);
    }
}
