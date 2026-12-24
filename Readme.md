# BeatSaberTheater

This is a Beat Saber mod that will play a video in the background of your maps. Use this to see the music
videos for your favorite songs while you play!

This mod is a rewrite/successor to the [Cinema mod](https://github.com/Kevga/BeatSaberCinema).

> **This is a fork** of [BeatSaberTheater](https://github.com/BeatSaberTheater/BeatSaberTheater), made for **Beat Saber 1.40.8**
> and mostly vibecoded, multiple independent agent checks and in game test were ran (no shit, im the player).
> For the original mod, see the upstream repository.

**This fork is not compatible with upstream repository once your library is migrated.** Do not migrate the library if you are only trying it out, this fork can read videos from both legacy and new file paths but not the other way round, nor can you undo the migration.

### What this fork adds

* **Auto sync:** matches the video's audio to the song and suggests offsets you can try and apply.
* **Finer sync controls:** ±5 ms steps, a playback speed slider, the offset shown against the map's default, and
  Revert sync.
* **Start sync:** every video start is measured against the song and nudged into place, including after pauses,
  seeks and Intro Skip. The Video Lead and Sync Correction settings control it.
* **Display settings in the Theater tab:** on/off, brightness, screen size, corner roundness, edge softness and
  bloom, applied live.
* **Brightness Limit:** dims bright scenes and flashes so the screen stays below a level you set.
* **Shared video library:** each video is downloaded once into `CustomLevels/TheaterLibrary`, and every map that
  uses it plays that file with its own sync.
* **Library screen in the Theater tab:** lists every video with the maps that use it. Use a video for this map,
  delete videos (including all unused ones), or turn a mapper's video off for one map.
* **Trim:** cuts parts out of a video, for example to fit a full music video to a TV-size map. Place the cuts yourself, or
  let **Auto** find them by matching the audio. It renders a new video into the library and keeps the original. Needs
  FFmpeg 5.1 or newer.
* **Import old videos:** moves the videos that older versions saved next to each map into the library (see
  [Upgrading from an older version](#upgrading-from-an-older-version)).
* **Fixes:** the environment override on 1.40.8, deleting a loaded video breaking all playback until a restart, and
  more.

## Installation

This mod is not yet available on BeatMods and must be installed manually.

### Manual Installation

1. Download the latest release from [here](https://github.com/BlankIsDumb/BeatSaberTheater/releases/latest).
2. Copy the contents of the zip into your current Beat Saber directory (the one with `Beat Saber.exe`).
3. That's it! Theater is now installed

### Upgrading from an older version

Older Theater versions saved each video in its map's folder. Those videos keep playing, but the library screen
doesn't manage them. To move them into the library, open Theater's settings (`Theater` in the mod list on the left
of the main menu), go to the `Library` tab, and select `Find old videos`. It shows what would be copied and deleted
without changing anything. `Import...` lists the map-folder files it will delete before it starts. Your sync
settings don't change.

### Dependencies

This mod has several dependencies, ensure they are all installed before launching the game. These dependencies
can be installed through your favorite mod manager (BSManager, ModAssistant, etc.).

#### Required

* BSIPA
* SongCore
* BS Utils
* SiraUtil
* BeatSaberPlaylistsLib
* ffmpeg
* BeatSaberMarkupLanguage

#### Optional

* BetterSongList

## Usage

Before you can see the videos for you songs, you must download them. Some songs are preconfigured with a video and
you will see a download button for them as shown below.

![Preconfigured Video Example](https://github.com/neboman11/BeatSaberTheater/blob/main/docs/images/preconfigured-video-example.png)

If no video is found, you can search for one to use in the `Gameplay Setup` menu on the left. Simply go to the
`Mods` tab, and then open the `Theater` menu.

![Search for Video Example](https://github.com/neboman11/BeatSaberTheater/blob/main/docs/images/search-for-video-example.png)

After you select `Search`, Theater will search YouTube for videos matching the selected song. Results will begin to
appear in a list as Theater finds them. Choose whichever video you want, and then hit download.

![Search Download Example](https://github.com/neboman11/BeatSaberTheater/blob/main/docs/images/search-download-example.png)

After the song downloads, you will be given a menu to adjust the timing of the video with the song.

![Timing Adjust Menu](https://github.com/neboman11/BeatSaberTheater/blob/main/docs/images/timing-adjust-menu.png)

This will allow you to sync them together and skip any non-music sections at the beginning of the video.
Hitting the `Preview`button will play both the video and song from the beginning, with the Beat Saber song
playing only in your right ear and the video audio playing in your left ear.

## Advanced Configuration

### Custom yt-dlp Parameters

Theater uses [yt-dlp](https://github.com/yt-dlp/yt-dlp) to download videos from YouTube and other sources. If you need to customize how yt-dlp behaves, you can provide a custom configuration file.

#### Configuration Options

Most Theater settings can be configured through the in-game settings menu. To access the settings:

1. In Beat Saber, in the list of mods on the left of the main menu, select `Theater`
2. The "General" tab turns Theater on or off and holds the environment and gameplay options
3. The "Downloads" tab contains download quality, format, timeout and yt-dlp auto-config settings
4. The "Visuals" tab contains visual customization and sync options
5. The "Library" tab imports videos saved by older versions

The **yt-dlp Auto Config** toggle controls how Theater handles yt-dlp configuration files:

* **Off (Default)**: Theater will search for a `yt-dlp.conf` file in the following locations (in order):
  1. `BeatSaber/UserData/yt-dlp.conf` - User-specific configuration
  2. `BeatSaber/Libs/Theater/yt-dlp.conf` - Global Theater configuration
  
  If found, Theater uses that configuration. If neither file exists, yt-dlp runs with `--ignore-config` to ignore system-wide configuration files.

* **On**: Theater skips all configuration file searches and allows yt-dlp to automatically resolve configuration according to its own rules, including system-wide configuration files.

#### Using a yt-dlp Configuration File

You can create a `yt-dlp.conf` file in either the `UserData` or `Library/Theater` directory to customize yt-dlp behavior. Example:

```conf
# Proxy settings
--proxy [PROXY URL]

# Network settings
--socket-timeout 30

# Video quality preferences
--format "bestvideo[height<=1080]+bestaudio/best"

# Output format
--prefer-ffmpeg
```

For a complete list of yt-dlp options, see the [yt-dlp documentation](https://github.com/yt-dlp/yt-dlp#general-options) and [yt-dlp configuration guide](https://github.com/yt-dlp/yt-dlp#configuration).

### Debug logging

For detailed sync and performance logs, set `"DebugLogging": true` in `UserData/BeatSaberTheater.json`. It's off by
default, because it costs a little every frame in songs and fills the log.

