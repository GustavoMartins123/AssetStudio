#nullable enable
using System;
using System.Globalization;

namespace AssetStudio.Tests.Endurance;

public enum EnduranceDurationProfile
{
    Custom,
    Minutes15,
    Hours1,
    Hours4,
    Hours8,
    Hours12
}

public static class EnduranceDurationProfiles
{
    public static TimeSpan GetDuration(EnduranceDurationProfile profile)
        => profile switch
        {
            EnduranceDurationProfile.Minutes15 => TimeSpan.FromMinutes(15),
            EnduranceDurationProfile.Hours1 => TimeSpan.FromHours(1),
            EnduranceDurationProfile.Hours4 => TimeSpan.FromHours(4),
            EnduranceDurationProfile.Hours8 => TimeSpan.FromHours(8),
            EnduranceDurationProfile.Hours12 => TimeSpan.FromHours(12),
            _ => TimeSpan.Zero
        };

    public static bool TryParse(string? value, out EnduranceDurationProfile profile)
    {
        profile = EnduranceDurationProfile.Custom;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "custom":
                profile = EnduranceDurationProfile.Custom;
                return true;
            case "15m":
            case "15min":
            case "15mins":
            case "minutes15":
                profile = EnduranceDurationProfile.Minutes15;
                return true;
            case "1h":
            case "1hr":
            case "1hour":
            case "hours1":
                profile = EnduranceDurationProfile.Hours1;
                return true;
            case "4h":
            case "4hr":
            case "4hours":
            case "hours4":
                profile = EnduranceDurationProfile.Hours4;
                return true;
            case "8h":
            case "8hr":
            case "8hours":
            case "hours8":
                profile = EnduranceDurationProfile.Hours8;
                return true;
            case "12h":
            case "12hr":
            case "12hours":
            case "hours12":
                profile = EnduranceDurationProfile.Hours12;
                return true;
            default:
                return false;
        }
    }

    public static int GetRecommendedSegmentCount(EnduranceDurationProfile profile, TimeSpan maxSegmentDuration)
    {
        if (maxSegmentDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSegmentDuration), "Segment duration must be positive.");
        }

        TimeSpan total = GetDuration(profile);
        if (total <= TimeSpan.Zero)
        {
            return 1;
        }

        long segmentTicks = maxSegmentDuration.Ticks;
        long totalTicks = total.Ticks;
        long count = ((totalTicks - 1) / segmentTicks) + 1;
        return count > int.MaxValue ? int.MaxValue : (int)Math.Max(1L, count);
    }
}

public sealed record EnduranceOptions(
    EnduranceDurationProfile Profile = EnduranceDurationProfile.Custom,
    TimeSpan? DurationOverride = null,
    int Seed = 42,
    int ProjectOpenCloseCycles = 100,
    int TabSwitchCycles = 1000,
    int AssetSelectionCycles = 10000,
    int FilterChangeCycles = 10000,
    int GalleryNavigationCycles = 250,
    int HierarchyExpandCollapseCycles = 200,
    int AnimationPlaybackTicks = 600,
    int ModelSwitchCycles = 60,
    int MaterialSwitchCycles = 120,
    int SceneSwitchCycles = 40,
    int AudioSwitchCycles = 80,
    int VideoSwitchCycles = 60,
    int CancellationCycles = 100,
    int ConsecutiveExportCycles = 25,
    int ConsecutiveEditCycles = 40,
    int IndexRebuildCycles = 25,
    string? ScenarioFilter = null,
    string? ReportDirectory = null,
    string? CheckpointPath = null,
    TimeSpan? SegmentDuration = null)
{
    public static EnduranceOptions FromEnvironment(EnduranceOptions? defaults = null)
    {
        EnduranceOptions opt = defaults ?? new EnduranceOptions();

        string? profileRaw = Environment.GetEnvironmentVariable("ASSETSTUDIO_ENDURANCE_PROFILE");
        if (EnduranceDurationProfiles.TryParse(profileRaw, out EnduranceDurationProfile parsedProfile))
        {
            opt = opt with { Profile = parsedProfile };
        }

        TimeSpan? durationOverride = ParsePositiveSeconds("ASSETSTUDIO_ENDURANCE_DURATION_SECONDS");
        if (durationOverride.HasValue)
        {
            opt = opt with { DurationOverride = durationOverride.Value };
        }

        int? seed = ParseSeed("ASSETSTUDIO_ENDURANCE_SEED");
        if (seed.HasValue)
        {
            opt = opt with { Seed = seed.Value };
        }

        string? scenarioRaw = Environment.GetEnvironmentVariable("ASSETSTUDIO_ENDURANCE_SCENARIOS");
        if (!string.IsNullOrWhiteSpace(scenarioRaw))
        {
            string trimmed = scenarioRaw.Trim();
            opt = opt with
            {
                ScenarioFilter = string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase) ? null : trimmed
            };
        }

        string? reportDir = Environment.GetEnvironmentVariable("ASSETSTUDIO_ENDURANCE_REPORT_DIR");
        if (!string.IsNullOrWhiteSpace(reportDir))
        {
            opt = opt with { ReportDirectory = reportDir.Trim() };
        }

        string? checkpointPath = Environment.GetEnvironmentVariable("ASSETSTUDIO_ENDURANCE_CHECKPOINT_PATH");
        if (!string.IsNullOrWhiteSpace(checkpointPath))
        {
            opt = opt with { CheckpointPath = checkpointPath.Trim() };
        }

        TimeSpan? segmentDuration = ParsePositiveSeconds("ASSETSTUDIO_ENDURANCE_SEGMENT_SECONDS");
        if (segmentDuration.HasValue)
        {
            opt = opt with { SegmentDuration = segmentDuration.Value };
        }

        opt = opt with
        {
            ProjectOpenCloseCycles = ParsePositiveInt("ASSETSTUDIO_ENDURANCE_PROJECT_OPEN_CLOSE_CYCLES") ?? opt.ProjectOpenCloseCycles,
            TabSwitchCycles = ParsePositiveInt("ASSETSTUDIO_ENDURANCE_TAB_SWITCH_CYCLES") ?? opt.TabSwitchCycles,
            AssetSelectionCycles = ParsePositiveInt("ASSETSTUDIO_ENDURANCE_ASSET_SELECTION_CYCLES") ?? opt.AssetSelectionCycles,
            FilterChangeCycles = ParsePositiveInt("ASSETSTUDIO_ENDURANCE_FILTER_CHANGE_CYCLES") ?? opt.FilterChangeCycles,
            GalleryNavigationCycles = ParsePositiveInt("ASSETSTUDIO_ENDURANCE_GALLERY_NAVIGATION_CYCLES") ?? opt.GalleryNavigationCycles,
            HierarchyExpandCollapseCycles = ParsePositiveInt("ASSETSTUDIO_ENDURANCE_HIERARCHY_EXPAND_COLLAPSE_CYCLES") ?? opt.HierarchyExpandCollapseCycles,
            AnimationPlaybackTicks = ParsePositiveInt("ASSETSTUDIO_ENDURANCE_ANIMATION_PLAYBACK_TICKS") ?? opt.AnimationPlaybackTicks,
            ModelSwitchCycles = ParsePositiveInt("ASSETSTUDIO_ENDURANCE_MODEL_SWITCH_CYCLES") ?? opt.ModelSwitchCycles,
            MaterialSwitchCycles = ParsePositiveInt("ASSETSTUDIO_ENDURANCE_MATERIAL_SWITCH_CYCLES") ?? opt.MaterialSwitchCycles,
            SceneSwitchCycles = ParsePositiveInt("ASSETSTUDIO_ENDURANCE_SCENE_SWITCH_CYCLES") ?? opt.SceneSwitchCycles,
            AudioSwitchCycles = ParsePositiveInt("ASSETSTUDIO_ENDURANCE_AUDIO_SWITCH_CYCLES") ?? opt.AudioSwitchCycles,
            VideoSwitchCycles = ParsePositiveInt("ASSETSTUDIO_ENDURANCE_VIDEO_SWITCH_CYCLES") ?? opt.VideoSwitchCycles,
            CancellationCycles = ParsePositiveInt("ASSETSTUDIO_ENDURANCE_CANCELLATION_CYCLES") ?? opt.CancellationCycles,
            ConsecutiveExportCycles = ParsePositiveInt("ASSETSTUDIO_ENDURANCE_CONSECUTIVE_EXPORT_CYCLES") ?? opt.ConsecutiveExportCycles,
            ConsecutiveEditCycles = ParsePositiveInt("ASSETSTUDIO_ENDURANCE_CONSECUTIVE_EDIT_CYCLES") ?? opt.ConsecutiveEditCycles,
            IndexRebuildCycles = ParsePositiveInt("ASSETSTUDIO_ENDURANCE_INDEX_REBUILD_CYCLES") ?? opt.IndexRebuildCycles
        };

        return opt;
    }

    private static int? ParsePositiveInt(string variableName)
    {
        string? raw = Environment.GetEnvironmentVariable(variableName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0
            ? parsed
            : null;
    }

    private static TimeSpan? ParsePositiveSeconds(string variableName)
    {
        string? raw = Environment.GetEnvironmentVariable(variableName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
            && double.IsFinite(seconds)
            && seconds > 0.0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return null;
    }

    private static int? ParseSeed(string variableName)
    {
        string? raw = Environment.GetEnvironmentVariable(variableName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string trimmed = raw.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (ulong.TryParse(trimmed[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong hexValue))
            {
                return unchecked((int)hexValue);
            }

            return null;
        }

        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int intValue))
        {
            return intValue;
        }

        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long longValue))
        {
            return longValue == long.MinValue ? 0 : (int)(Math.Abs(longValue) % int.MaxValue);
        }

        return null;
    }
}
