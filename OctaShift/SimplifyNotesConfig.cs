using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using NAudio.Midi;

namespace OctaShift
{
    internal enum SimplifyNotesMode
    {
        Off,
        Auto,
        Advanced
    }

    /// <summary>
    /// How notes are chosen when more than the limit start at the same time.
    /// </summary>
    internal enum NoteKeepStrategy
    {
        /// <summary>Track is left untouched.</summary>
        Off,

        /// <summary>Existing behaviour: evenly spread picks from lowest to highest (middle when limit is 1).</summary>
        Default,

        /// <summary>Keep the lowest notes (e.g. power chords).</summary>
        Lowest,

        /// <summary>Keep the highest notes.</summary>
        Highest,

        /// <summary>Drop every note of the track (the track is silenced).</summary>
        Exclude
    }

    internal sealed class TrackSimplifyRule
    {
        public string Name { get; set; } = string.Empty;

        public int Index { get; set; }

        public NoteKeepStrategy Strategy { get; set; } = NoteKeepStrategy.Off;

        public int Limit { get; set; } = 3;
    }

    /// <summary>
    /// Per-track configuration for the Advanced mode, persisted as JSON in
    /// <c>Properties.Settings.Default.SimplifyNotesAdvanced</c>.
    /// </summary>
    internal sealed class AdvancedSimplifyConfig
    {
        public const int MinLimit = 1;
        public const int MaxLimit = 127;
        public const int DefaultLimit = 3;

        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            Converters = { new JsonStringEnumConverter() }
        };

        /// <summary>Strategy used for tracks that have no matching rule (Off or Default only).</summary>
        public NoteKeepStrategy UnmatchedStrategy { get; set; } = NoteKeepStrategy.Off;

        public List<TrackSimplifyRule> Rules { get; set; } = new();

        public static AdvancedSimplifyConfig Deserialize(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return new AdvancedSimplifyConfig();

            try
            {
                var parsed = JsonSerializer.Deserialize<AdvancedSimplifyConfig>(json, SerializerOptions);
                if (parsed == null)
                    return new AdvancedSimplifyConfig();

                parsed.Normalize();
                return parsed;
            }
            catch (JsonException)
            {
                return new AdvancedSimplifyConfig();
            }
            catch (NotSupportedException)
            {
                return new AdvancedSimplifyConfig();
            }
        }

        public string Serialize()
        {
            Normalize();
            return JsonSerializer.Serialize(this, SerializerOptions);
        }

        public AdvancedSimplifyConfig Clone()
        {
            return Deserialize(Serialize());
        }

        public void Normalize()
        {
            if (UnmatchedStrategy != NoteKeepStrategy.Off && UnmatchedStrategy != NoteKeepStrategy.Default)
                UnmatchedStrategy = NoteKeepStrategy.Off;

            Rules ??= new List<TrackSimplifyRule>();

            foreach (var rule in Rules)
            {
                if (rule.Limit < MinLimit || rule.Limit > MaxLimit)
                    rule.Limit = DefaultLimit;

                if (!Enum.IsDefined(typeof(NoteKeepStrategy), rule.Strategy))
                    rule.Strategy = NoteKeepStrategy.Off;

                rule.Name = NormalizeName(rule.Name);

                if (rule.Index < 0)
                    rule.Index = 0;
            }
        }

        public static string NormalizeName(string? name)
        {
            return (name ?? string.Empty).Trim();
        }

        private static string MatchKey(string? name)
        {
            return NormalizeName(name).ToLowerInvariant();
        }

        /// <summary>
        /// Looser variant used when no exact name match exists, so that tracks called
        /// "Piano 1", "Piano.2" or "Piano #3" in other files still match a "Piano" rule.
        /// </summary>
        private static string LooseMatchKey(string? name)
        {
            string key = MatchKey(name);

            if (key.Length == 0)
                return key;

            return System.Text.RegularExpressions.Regex.Replace(key, @"[\s._\-]*#?\d+$", string.Empty);
        }

        /// <summary>
        /// Key used to group tracks with equivalent names (e.g. "Piano 1" and "Piano 2")
        /// so a batch can be configured with a single row per instrument.
        /// </summary>
        public static string GroupKey(string? name)
        {
            return LooseMatchKey(name);
        }

        public TrackSimplifyRule? FindRule(string? trackName, int trackIndex)
        {
            if (Rules == null || Rules.Count == 0)
                return null;

            string key = MatchKey(trackName);

            if (key.Length > 0)
            {
                // Named tracks are matched by name, so a rule configured for one file
                // never leaks onto a differently named track of another file.
                // An explicit Off rule still matches, so it can override the fallback.
                var exact = Rules.FirstOrDefault(r => MatchKey(r.Name) == key);
                if (exact != null)
                    return exact;

                string looseKey = LooseMatchKey(trackName);
                if (looseKey.Length > 0)
                {
                    var loose = Rules.FirstOrDefault(r =>
                        MatchKey(r.Name).Length > 0 && LooseMatchKey(r.Name) == looseKey);

                    if (loose != null)
                        return loose;
                }

                return null;
            }

            // Tracks without a name fall back to their position in the collection.
            return Rules.FirstOrDefault(r => string.IsNullOrWhiteSpace(r.Name) && r.Index == trackIndex);
        }

        public void SetRule(string? trackName, int trackIndex, NoteKeepStrategy strategy, int limit)
        {
            Rules ??= new List<TrackSimplifyRule>();

            string name = NormalizeName(trackName);

            var existing = Rules.FirstOrDefault(r =>
                name.Length > 0
                    ? MatchKey(r.Name) == MatchKey(name)
                    : string.IsNullOrWhiteSpace(r.Name) && r.Index == trackIndex);

            if (existing == null)
            {
                existing = new TrackSimplifyRule
                {
                    Name = name,
                    Index = trackIndex
                };
                Rules.Add(existing);
            }

            existing.Name = name;

            // Position only identifies unnamed tracks; named tracks are matched by name.
            if (name.Length == 0)
                existing.Index = trackIndex;

            existing.Strategy = strategy;
            existing.Limit = ClampLimit(limit);
        }

        public static int ClampLimit(int limit)
        {
            if (limit < MinLimit) return MinLimit;
            if (limit > MaxLimit) return MaxLimit;
            return limit;
        }
    }

    internal static class NoteSelector
    {
        /// <summary>
        /// Picks which notes survive when more than <paramref name="limit"/> notes start at
        /// the same time. <paramref name="sortedAscending"/> must be ordered from lowest to highest.
        /// </summary>
        public static List<NoteOnEvent> SelectKeepNotes(
            List<NoteOnEvent> sortedAscending,
            NoteKeepStrategy strategy,
            int limit)
        {
            if (strategy == NoteKeepStrategy.Exclude)
                return new List<NoteOnEvent>();

            if (strategy == NoteKeepStrategy.Off || limit <= 0 || sortedAscending.Count <= limit)
                return new List<NoteOnEvent>(sortedAscending);

            if (strategy == NoteKeepStrategy.Lowest)
                return sortedAscending.Take(limit).ToList();

            if (strategy == NoteKeepStrategy.Highest)
                return sortedAscending.Skip(sortedAscending.Count - limit).ToList();

            if (limit == 1)
                return new List<NoteOnEvent> { sortedAscending[sortedAscending.Count / 2] };

            var keep = new List<NoteOnEvent>(limit);
            double step = (sortedAscending.Count - 1) / (double)(limit - 1);

            for (int i = 0; i < limit; i++)
            {
                int idx = (int)Math.Round(i * step);
                if (idx < 0) idx = 0;
                if (idx > sortedAscending.Count - 1) idx = sortedAscending.Count - 1;
                keep.Add(sortedAscending[idx]);
            }

            return keep;
        }
    }

    /// <summary>
    /// Editable row used by the per-track configuration window.
    /// </summary>
    internal sealed class TrackSimplifyRow : INotifyPropertyChanged
    {
        private NoteKeepStrategy _strategy = NoteKeepStrategy.Off;
        private int _limit = AdvancedSimplifyConfig.DefaultLimit;

        public TrackSimplifyRow(int trackIndex, string? trackName, string channels, int maxSimultaneous, string filesText = "")
        {
            TrackIndex = trackIndex;
            TrackName = AdvancedSimplifyConfig.NormalizeName(trackName);
            Channels = channels;
            MaxSimultaneous = maxSimultaneous;
            FilesText = filesText;
        }

        public int TrackIndex { get; }

        public string TrackName { get; }

        public string Channels { get; }

        public int MaxSimultaneous { get; }

        /// <summary>How many of the queued files contain this track (combined view only).</summary>
        public string FilesText { get; }

        public string DisplayName => TrackName.Length > 0 ? TrackName : $"Track {TrackIndex + 1}";

        public NoteKeepStrategy Strategy
        {
            get => _strategy;
            set
            {
                if (_strategy == value) return;
                _strategy = value;
                OnPropertyChanged(nameof(Strategy));
                OnPropertyChanged(nameof(IsLimitEnabled));
            }
        }

        public int Limit
        {
            get => _limit;
            set
            {
                int clamped = AdvancedSimplifyConfig.ClampLimit(value);
                if (_limit == clamped) return;
                _limit = clamped;
                OnPropertyChanged(nameof(Limit));
            }
        }

        public bool IsLimitEnabled =>
            _strategy != NoteKeepStrategy.Off && _strategy != NoteKeepStrategy.Exclude;

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    /// <summary>
    /// One configurable unit of a MIDI file: a whole track, or a single channel of a track
    /// when the file keeps every instrument in one track.
    /// </summary>
    internal readonly struct MidiTrackPart
    {
        public MidiTrackPart(int trackIndex, int channel, string? name)
        {
            TrackIndex = trackIndex;
            Channel = channel;
            Name = name;
        }

        public int TrackIndex { get; }

        /// <summary>1-based MIDI channel, or 0 when the part is the whole track.</summary>
        public int Channel { get; }

        public string? Name { get; }
    }

    internal static class MidiTrackInspector
    {
        internal const int PercussionChannel = 10;

        /// <summary>
        /// Splits a collection into the units the per-track limit works on. A file that keeps
        /// all of its notes in one track (the usual format 0 layout) would otherwise show up
        /// as a single track, so that one track is opened up into a part per channel.
        /// </summary>
        public static List<MidiTrackPart> EnumerateParts(MidiEventCollection events)
        {
            var parts = new List<MidiTrackPart>();

            if (events == null)
                return parts;

            var trackChannels = new List<List<int>>(events.Tracks);
            int playableTracks = 0;
            int onlyPlayableTrack = -1;

            for (int t = 0; t < events.Tracks; t++)
            {
                List<int> channels = GetPlayableChannels(events[t]);
                trackChannels.Add(channels);

                if (channels.Count > 0)
                {
                    playableTracks++;
                    onlyPlayableTrack = t;
                }
            }

            bool splitByChannel = playableTracks == 1 && trackChannels[onlyPlayableTrack].Count > 1;

            for (int t = 0; t < events.Tracks; t++)
            {
                if (splitByChannel && t == onlyPlayableTrack)
                {
                    foreach (int channel in trackChannels[t])
                        parts.Add(new MidiTrackPart(t, channel, GetChannelName(events[t], channel)));
                }
                else
                {
                    parts.Add(new MidiTrackPart(t, 0, GetTrackName(events[t])));
                }
            }

            return parts;
        }

        /// <summary>
        /// Rewrites a collection whose music sits in one track into one track per channel, the
        /// way a sequencer lays out a format 0 file. Collections that already use several tracks
        /// are returned unchanged. Tempo, key and time signature events stay with the first
        /// written track, and every channel keeps its own program changes.
        /// </summary>
        public static MidiEventCollection SplitTracksByChannel(MidiEventCollection source)
        {
            if (source == null)
                return source!;

            var channelParts = EnumerateParts(source).Where(p => p.Channel > 0).ToList();

            if (channelParts.Count == 0)
                return source;

            var splitTracks = new HashSet<int>(channelParts.Select(p => p.TrackIndex));

            // Several tracks mean one track per channel already, which is a format 1 file.
            var split = new MidiEventCollection(1, source.DeltaTicksPerQuarterNote);

            for (int t = 0; t < source.Tracks; t++)
            {
                if (splitTracks.Contains(t))
                    continue;

                IList<MidiEvent> copy = split.AddTrack();

                foreach (var ev in source[t])
                    copy.Add(ev);
            }

            bool globalEventsWritten = false;

            foreach (int track in splitTracks.OrderBy(t => t))
            {
                var byChannel = new SortedDictionary<int, IList<MidiEvent>>();
                var globalEvents = new List<MidiEvent>();

                foreach (var ev in source[track])
                {
                    if (TryGetChannel(ev, out int channel))
                    {
                        if (!byChannel.TryGetValue(channel, out IList<MidiEvent>? channelEvents))
                        {
                            channelEvents = new List<MidiEvent>();
                            byChannel[channel] = channelEvents;
                        }

                        channelEvents.Add(ev);
                    }
                    else if (ev is MetaEvent meta)
                    {
                        // RebuildCleanMidi writes a fresh end-of-track event for every track.
                        if (meta.MetaEventType != MetaEventType.EndTrack)
                            globalEvents.Add(ev);
                    }
                    else
                    {
                        globalEvents.Add(ev);
                    }
                }

                foreach (var pair in byChannel)
                {
                    IList<MidiEvent> part = split.AddTrack();

                    part.Add(new TextEvent(
                        GetPartName(source[track], pair.Key),
                        MetaEventType.SequenceTrackName,
                        0));

                    if (!globalEventsWritten)
                    {
                        globalEventsWritten = true;

                        foreach (var ev in globalEvents.OrderBy(e => e.AbsoluteTime))
                            part.Add(ev);
                    }

                    foreach (var ev in pair.Value.OrderBy(e => e.AbsoluteTime))
                        part.Add(ev);
                }
            }

            return split;
        }

        private static bool TryGetChannel(MidiEvent midiEvent, out int channel)
        {
            switch (midiEvent)
            {
                case NoteEvent note:
                    channel = note.Channel;
                    return true;
                case PatchChangeEvent patch:
                    channel = patch.Channel;
                    return true;
                case ControlChangeEvent control:
                    channel = control.Channel;
                    return true;
                case PitchWheelChangeEvent wheel:
                    channel = wheel.Channel;
                    return true;
                case ChannelAfterTouchEvent afterTouch:
                    channel = afterTouch.Channel;
                    return true;
                default:
                    channel = 0;
                    return false;
            }
        }

        private static string GetPartName(IEnumerable<MidiEvent> trackEvents, int channel)
        {
            return channel == PercussionChannel
                ? $"Percussion (ch {channel})"
                : GetChannelName(trackEvents, channel);
        }

        /// <summary>
        /// True when the event is a note-on that belongs to <paramref name="channel"/>
        /// (0 matches every channel). Percussion and note-ons with zero velocity never count.
        /// </summary>
        public static bool IsManagedNote(MidiEvent midiEvent, int channel)
        {
            return midiEvent is NoteOnEvent on &&
                   on.Velocity > 0 &&
                   on.Channel != PercussionChannel &&
                   (channel == 0 || on.Channel == channel);
        }

        /// <summary>
        /// Lists the playable parts of a MIDI file together with the configuration
        /// that currently applies to each of them.
        /// </summary>
        public static List<TrackSimplifyRow> Inspect(string path, AdvancedSimplifyConfig config, out int skippedTracks)
        {
            var midi = new MidiFile(path, false);
            return BuildRows(midi.Events, config, out skippedTracks);
        }

        private static List<TrackSimplifyRow> BuildRows(
            MidiEventCollection events, AdvancedSimplifyConfig config, out int skippedTracks)
        {
            var rows = new List<TrackSimplifyRow>();
            skippedTracks = 0;

            foreach (MidiTrackPart part in EnumerateParts(events))
            {
                var noteOns = new List<NoteOnEvent>();

                foreach (var ev in events[part.TrackIndex])
                {
                    if (IsManagedNote(ev, part.Channel))
                        noteOns.Add((NoteOnEvent)ev);
                }

                if (noteOns.Count == 0)
                {
                    if (part.Channel == 0)
                        skippedTracks++;

                    continue;
                }

                int maxSimultaneous = noteOns
                    .GroupBy(n => n.AbsoluteTime)
                    .Select(g => g.Count())
                    .DefaultIfEmpty(0)
                    .Max();

                string channels = string.Join(", ",
                    noteOns.Select(n => n.Channel).Distinct().OrderBy(c => c));

                var row = new TrackSimplifyRow(part.TrackIndex, part.Name, channels, maxSimultaneous);

                var rule = config.FindRule(part.Name, part.TrackIndex);

                if (rule != null)
                {
                    row.Strategy = rule.Strategy;
                    row.Limit = rule.Limit;
                }
                else
                {
                    row.Strategy = config.UnmatchedStrategy;
                    row.Limit = AdvancedSimplifyConfig.DefaultLimit;
                }

                rows.Add(row);
            }

            return rows;
        }

        private sealed class CombinedTrack
        {
            public CombinedTrack(string name)
            {
                Name = name;
            }

            public string Name { get; }

            public int FileCount { get; set; }

            public int MaxSimultaneous { get; set; }

            public HashSet<int> Channels { get; } = new();
        }

        /// <summary>
        /// Builds one row per distinct named track across every queued file, so a batch
        /// can be configured once. Unnamed tracks cannot be identified reliably across
        /// files and are reported instead of listed; they are configured per file.
        /// </summary>
        public static List<TrackSimplifyRow> BuildCombinedCatalog(
            IEnumerable<string> paths,
            AdvancedSimplifyConfig config,
            out int unnamedTracks,
            out List<string> unreadableFiles)
        {
            unnamedTracks = 0;
            unreadableFiles = new List<string>();

            var allPaths = (paths ?? Enumerable.Empty<string>()).ToList();
            var order = new List<string>();
            var aggregate = new Dictionary<string, CombinedTrack>(StringComparer.OrdinalIgnoreCase);

            foreach (string path in allPaths)
            {
                List<TrackSimplifyRow> rows;

                try
                {
                    rows = Inspect(path, config, out _);
                }
                catch
                {
                    unreadableFiles.Add(Path.GetFileName(path));
                    continue;
                }

                foreach (TrackSimplifyRow row in rows)
                {
                    if (row.TrackName.Length == 0)
                    {
                        unnamedTracks++;
                        continue;
                    }

                    string key = AdvancedSimplifyConfig.GroupKey(row.TrackName);

                    if (!aggregate.TryGetValue(key, out CombinedTrack? combined))
                    {
                        combined = new CombinedTrack(row.TrackName);
                        aggregate[key] = combined;
                        order.Add(key);
                    }

                    combined.FileCount++;
                    combined.MaxSimultaneous = Math.Max(combined.MaxSimultaneous, row.MaxSimultaneous);

                    foreach (string channel in row.Channels.Split(','))
                    {
                        if (int.TryParse(channel.Trim(), out int channelNumber))
                            combined.Channels.Add(channelNumber);
                    }
                }
            }

            var result = new List<TrackSimplifyRow>(order.Count);

            foreach (string name in order)
            {
                CombinedTrack combined = aggregate[name];

                string channels = string.Join(", ", combined.Channels.OrderBy(c => c));
                string filesText = allPaths.Count > 0
                    ? $"{combined.FileCount}/{allPaths.Count} files"
                    : $"{combined.FileCount} files";

                var row = new TrackSimplifyRow(-1, combined.Name, channels, combined.MaxSimultaneous, filesText);
                TrackSimplifyRule? rule = config.FindRule(combined.Name, -1);

                row.Strategy = rule != null ? rule.Strategy : config.UnmatchedStrategy;
                row.Limit = rule != null ? rule.Limit : AdvancedSimplifyConfig.DefaultLimit;

                result.Add(row);
            }

            return result;
        }

        /// <summary>Returns the display name for a track of an already-loaded collection.</summary>
        public static string? GetTrackName(IEnumerable<MidiEvent> trackEvents)
        {
            foreach (var ev in trackEvents)
            {
                if (ev is TextEvent text && text.MetaEventType == MetaEventType.SequenceTrackName)
                    return string.IsNullOrWhiteSpace(text.Text) ? null : text.Text;
            }

            return null;
        }

        private static List<int> GetPlayableChannels(IEnumerable<MidiEvent> trackEvents)
        {
            var channels = new SortedSet<int>();

            foreach (var ev in trackEvents)
            {
                if (IsManagedNote(ev, 0))
                    channels.Add(((NoteOnEvent)ev).Channel);
            }

            return channels.ToList();
        }

        /// <summary>
        /// Names a channel of a single-track file. An instrument name meta event wins when the
        /// file places one, otherwise the patch that carries most of the channel's notes is used.
        /// The channel number is always part of the name, so two channels playing the same patch
        /// stay distinguishable in the configuration list.
        /// </summary>
        private static string GetChannelName(IEnumerable<MidiEvent> trackEvents, int channel)
        {
            string? instrumentName = null;
            int currentProgram = -1;
            int programChannel = 0;

            var noteCounts = new Dictionary<int, int>();
            var programOrder = new List<int>();

            foreach (var ev in trackEvents)
            {
                switch (ev)
                {
                    case PatchChangeEvent patch:
                        programChannel = patch.Channel;

                        if (patch.Channel == channel)
                        {
                            currentProgram = patch.Patch;

                            if (!noteCounts.ContainsKey(currentProgram))
                            {
                                noteCounts[currentProgram] = 0;
                                programOrder.Add(currentProgram);
                            }
                        }
                        break;

                    case NoteOnEvent on when on.Channel == channel && on.Velocity > 0:
                        if (currentProgram >= 0)
                            noteCounts[currentProgram]++;
                        break;

                    case TextEvent text when text.MetaEventType == MetaEventType.TrackInstrumentName:
                        if (instrumentName == null && programChannel == channel)
                        {
                            string trimmed = (text.Text ?? string.Empty).Trim();

                            if (trimmed.Length > 0)
                                instrumentName = trimmed;
                        }
                        break;
                }
            }

            if (instrumentName != null)
                return $"{instrumentName} (ch {channel})";

            int bestPatch = -1;
            int bestNotes = 0;

            foreach (int patch in programOrder)
            {
                int notes = noteCounts[patch];

                if (notes > bestNotes)
                {
                    bestNotes = notes;
                    bestPatch = patch;
                }
            }

            if (bestPatch < 0)
                return $"Channel {channel}";

            string patchName = PrettyPatchName(PatchChangeEvent.GetPatchName(bestPatch));

            return patchName.Length > 0
                ? $"{patchName} (ch {channel})"
                : $"Channel {channel}";
        }

        private static string PrettyPatchName(string name)
        {
            string trimmed = (name ?? string.Empty).Trim();

            int open = trimmed.IndexOf('(');

            if (open > 0 && trimmed[open - 1] != ' ')
                trimmed = trimmed.Insert(open, " ");

            return trimmed;
        }
    }
}
