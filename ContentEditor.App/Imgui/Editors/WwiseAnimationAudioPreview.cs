using System.Collections;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using ContentPatcher;
using ReeLib;
using ReeLib.Clip;
using ReeLib.Common;
using ReeLib.Mot;
using ReeLib.Wel;

namespace ContentEditor.App.ImguiHandling;

internal enum WwiseAudioSourceKind
{
    Other,
    Voice,
    Sfx,
}

internal enum WwiseAnimationAudioMode
{
    All,
    VoiceOnly,
    SfxOnly,
}

internal sealed record WwiseTriggerSource(string Id, string DisplayName, WwiseAudioSourceKind DefaultKind);
internal readonly record struct WwiseSourceMixProfile(WwiseAudioSourceKind Kind, float Gain);
internal sealed record WwiseAnimationTriggerKey(float Frame, PropertyType Type, NoHermiteKey Key, string EventIds);

/// <summary>
/// Builds a cached, mixed audio track from the Wwise triggers in the active animation.
/// Event audio is rendered by the same WWiser/vgmstream path used by the Wwise bank editor.
/// </summary>
internal sealed class WwiseAnimationAudioPreview : IDisposable
{
    private const int MixSampleRate = 48000;
    private const int MixChannels = 2;
    private const int MixCycleCount = 4;
    private readonly ContentWorkspace workspace;
    private readonly string cacheDirectory;
    private readonly Dictionary<string, string[]> decodedEvents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> lastVariantByEvent = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WwiseAudioFileEditor> bankEditors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileHandle> resolvedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> eventBankPathCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object statusLock = new();
    private string status = "Wwise audio is off.";
    private bool disposed;

    private Dictionary<uint, List<EventLink>>? eventMappings;
    private Dictionary<uint, List<EventLink>>? bundleEventMappings;
    private sealed record EventLink(uint EventId, string? BankPath, string SourceId, string SourceName, WwiseAudioSourceKind DefaultKind);
    private sealed record TriggerEvent(float Frame, uint TriggerId, uint EventId, string BankPath, string TriggerName, string SourceId, WwiseAudioSourceKind SourceKind, float Gain);
    private sealed record PcmWave(int SampleRate, int Channels, short[] Samples)
    {
        public int FrameCount => Samples.Length / Channels;
    }

    public string Status { get { lock (statusLock) return status; } }

    public WwiseAnimationAudioPreview(ContentWorkspace workspace)
    {
        this.workspace = workspace;
        cacheDirectory = Path.Combine(Path.GetTempPath(), "REE-Content-Editor", "WwiseAnimation", Guid.NewGuid().ToString("N"));
    }

    public async Task<string> PrepareAsync(
        MotFile motion,
        float frameRate,
        float playbackSpeed,
        float startFrame,
        WwiseAnimationAudioMode mode,
        IReadOnlyDictionary<string, WwiseSourceMixProfile> sourceProfiles,
        CancellationToken cancellationToken)
    {
        if (disposed) throw new ObjectDisposedException(nameof(WwiseAnimationAudioPreview));
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Animation audio preview currently requires Windows.");
        if (motion == null) throw new InvalidOperationException("Choose an animation before preparing Wwise audio.");
        frameRate = frameRate > 0 ? frameRate : 60;
        playbackSpeed = playbackSpeed > 0 ? playbackSpeed : 1;
        startFrame = Math.Clamp(startFrame, 0, motion.Header.frameCount);

        var mapping = ReadEventMappings();
        var triggerEvents = ReadAnimationTriggers(motion, mapping, mode, sourceProfiles);
        if (triggerEvents.Count == 0) {
            var reason = mode switch {
                WwiseAnimationAudioMode.VoiceOnly => "No VO triggers are assigned in the Wwise mix settings.",
                WwiseAnimationAudioMode.SfxOnly => "No SFX triggers are assigned in the Wwise mix settings.",
                _ => "No Wwise trigger keys in this animation match an open WEL or .user.2 event list in the active Bundle.",
            };
            throw new InvalidOperationException(reason);
        }

        var uniqueEvents = triggerEvents
            .Select(item => (item.EventId, item.BankPath))
            .Distinct()
            .ToArray();
        var skippedEventKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Directory.CreateDirectory(cacheDirectory);
        for (var i = 0; i < uniqueEvents.Length; i++) {
            cancellationToken.ThrowIfCancellationRequested();
            var (eventId, bankPath) = uniqueEvents[i];
            var key = MakeEventCacheKey(eventId, bankPath);
            if (decodedEvents.TryGetValue(key, out var cached) && cached.Length > 0 && cached.All(File.Exists)) continue;

            SetStatus($"Preparing Wwise Event {i + 1}/{uniqueEvents.Length}: {eventId}…");
            try {
                var bankHandle = ResolveFile(bankPath);
                if (bankHandle == null) throw new InvalidOperationException($"Could not resolve the sound bank from the WEL/.user.2 data: {bankPath}");
                if (!WwiseAudioFileEditor.TryCreate(workspace, bankHandle, out var audioEditor) || audioEditor == null) {
                    throw new InvalidDataException($"The linked file is not a supported Wwise sound bank: {bankPath}");
                }

                if (!bankEditors.TryGetValue(bankPath, out var cachedEditor)) {
                    bankEditors[bankPath] = audioEditor;
                    cachedEditor = audioEditor;
                } else {
                    audioEditor.Dispose();
                    audioEditor = cachedEditor;
                }

                var mediaBank = ResolveCompanionMediaBank(bankHandle);
                var mediaPackage = ResolveCompanionPackage(bankPath, bankHandle);
                audioEditor.SetAnimationCompanionMedia(mediaBank, mediaPackage);

                var bankCacheId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bankPath)))[..16];
                var eventDirectory = Path.Combine(cacheDirectory, "events", bankCacheId);
                var wavPaths = await audioEditor.PrepareEventAudioForAnimationAsync(eventId, eventDirectory, cancellationToken);
                decodedEvents[key] = wavPaths;
            } catch (OperationCanceledException) {
                throw;
            } catch (Exception e) {
                skippedEventKeys.Add(key);
                var reason = e.GetBaseException().Message;
                Logger.Warn($"Skipping unplayable Wwise Event {eventId} in the animation: {reason}");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (skippedEventKeys.Count > 0) {
            triggerEvents = triggerEvents
                .Where(item => !skippedEventKeys.Contains(MakeEventCacheKey(item.EventId, item.BankPath)))
                .ToList();
        }
        var playableUniqueEvents = uniqueEvents
            .Where(item => !skippedEventKeys.Contains(MakeEventCacheKey(item.EventId, item.BankPath)))
            .ToArray();
        var chosenVariants = ChooseEventVariants(triggerEvents);
        var signature = ComputeSignature(motion, frameRate, playbackSpeed, startFrame, mode, triggerEvents, chosenVariants);
        var mixPath = Path.Combine(cacheDirectory, $"timeline-{signature:X8}.wav");
        if (!File.Exists(mixPath)) {
            SetStatus("Mixing animation Wwise audio…");
            try {
                await Task.Run(() => WriteMixedTimeline(mixPath, motion, frameRate, playbackSpeed, startFrame, triggerEvents, chosenVariants, cancellationToken), cancellationToken);
            } catch {
                try { File.Delete(mixPath); } catch { }
                throw;
            }
        }
        var variantCount = playableUniqueEvents.Select(item => decodedEvents[MakeEventCacheKey(item.EventId, item.BankPath)].Length).DefaultIfEmpty(0).Max();
        if (skippedEventKeys.Count == 0) {
            SetStatus($"Ready · {triggerEvents.Count} trigger(s) · {playableUniqueEvents.Length} Event(s) · up to {variantCount} variant(s)");
        } else if (playableUniqueEvents.Length == 0) {
            SetStatus($"No playable audio · skipped {skippedEventKeys.Count} Event(s) (see Log)");
        } else {
            SetStatus($"Ready · {triggerEvents.Count} trigger(s) · {playableUniqueEvents.Length} Event(s) · skipped {skippedEventKeys.Count} (see Log)");
        }
        return mixPath;
    }

    public IReadOnlyList<WwiseTriggerSource> GetTriggerSources()
    {
        return ReadEventMappings().Values
            .SelectMany(links => links)
            .GroupBy(link => link.SourceId, StringComparer.OrdinalIgnoreCase)
            .Select(group => new WwiseTriggerSource(group.Key, group.First().SourceName, group.First().DefaultKind))
            .OrderBy(source => source.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public void RefreshEventMappings()
    {
        eventMappings = null;
        bundleEventMappings = null;
        eventBankPathCache.Clear();
    }

    public IReadOnlyList<WwiseAnimationTriggerKey> GetEditableAnimationTriggerKeys(MotFile motion, bool mappedOnly = true)
    {
        var mappings = ReadEventMappings(bundleOnly: true);
        var rows = new List<WwiseAnimationTriggerKey>();
        var visitedTracks = new HashSet<ClipTrack>(ReferenceEqualityComparer.Instance);
        var visitedKeys = new HashSet<NoHermiteKey>(ReferenceEqualityComparer.Instance);
        var seenTriggerEntries = new HashSet<(float Frame, PropertyType Type, string Value)>();
        foreach (var clip in motion.Clips) {
            foreach (var root in clip.ClipEntry.Tracks) {
                var pending = new Stack<ClipTrack>();
                pending.Push(root);
                while (pending.Count > 0) {
                    var track = pending.Pop();
                    if (!visitedTracks.Add(track)) continue;
                    foreach (var child in track.ChildTracks) pending.Push(child);
                    foreach (var property in track.Properties) {
                        var type = property.Info.DataType;
                        if (!IsTriggerIdProperty(property.Info.FunctionName)
                            || property.Keys == null || type is not (PropertyType.Str16 or PropertyType.U32)) continue;
                        foreach (var key in property.Keys.OfType<NoHermiteKey>()) {
                            if (!visitedKeys.Add(key)) continue;
                            if (!TryGetKeyTriggerIds(type, key.Value, out var triggerIds)) continue;
                            var valueText = key.Value?.ToString() ?? string.Empty;
                            var eventIds = triggerIds
                                .Where(mappings.ContainsKey)
                                .SelectMany(id => mappings[id])
                                .Select(link => link.EventId)
                                .Distinct()
                                .ToArray();
                            if ((mappedOnly && eventIds.Length == 0) || !seenTriggerEntries.Add((key.frame, type, valueText))) continue;
                            rows.Add(new WwiseAnimationTriggerKey(key.frame, type, key, eventIds.Length == 0 ? "—" : string.Join(", ", eventIds)));
                        }
                    }
                }
            }
        }
        return rows.OrderBy(row => row.Frame).ToArray();
    }

    public bool Play(string path, bool loop) => NativeWavePlayer.Play(path, loop);
    public void Stop() => NativeWavePlayer.Stop();

    public static int GetTriggerKeySignature(MotFile motion)
    {
        var hash = new HashCode();
        foreach (var clip in motion.Clips) {
            foreach (var root in clip.ClipEntry.Tracks) {
                var pending = new Stack<ClipTrack>();
                pending.Push(root);
                while (pending.Count > 0) {
                    var track = pending.Pop();
                    foreach (var child in track.ChildTracks) pending.Push(child);
                    foreach (var property in track.Properties) {
                        if (!IsTriggerIdProperty(property.Info.FunctionName) || property.Keys == null) continue;
                        hash.Add(property.Info.DataType);
                        foreach (var key in property.Keys) {
                            hash.Add(key.frame);
                            hash.Add((key as NoHermiteKey)?.Value?.ToString(), StringComparer.Ordinal);
                        }
                    }
                }
            }
        }
        return hash.ToHashCode();
    }

    private void SetStatus(string value)
    {
        lock (statusLock) status = value;
    }

    private static bool IsTriggerIdProperty(string? functionName)
        => string.Equals(functionName, "TriggerIdName", StringComparison.OrdinalIgnoreCase)
            || string.Equals(functionName, "TriggerId", StringComparison.OrdinalIgnoreCase);

    private Dictionary<uint, List<EventLink>> ReadEventMappings(bool bundleOnly = false)
    {
        if (bundleOnly && bundleEventMappings != null) return bundleEventMappings;
        if (!bundleOnly && eventMappings != null) return eventMappings;
        var mappings = new Dictionary<uint, List<EventLink>>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var handle in GetMappingFiles(bundleOnly)) {
            var identity = handle.TargetPath ?? handle.Filepath;
            if (!seen.Add(identity)) continue;
            var displayName = Path.GetFileName(identity);
            if (string.IsNullOrWhiteSpace(displayName)) displayName = identity;
            var sourceLink = new EventLink(0, null, identity, displayName, GuessSourceKind(identity));
            try {
                if (handle.Format.format == KnownFileFormats.EventList) {
                    var wel = handle.GetFile<WelFile>();
                    foreach (var entry in wel.Events) AddMapping(mappings, entry.triggerId, sourceLink with { EventId = entry.eventId, BankPath = wel.BankPath });
                } else {
                    foreach (var rsz in GetRszFiles(handle)) AddRszMappings(mappings, rsz, sourceLink);
                }
            } catch (Exception e) {
                Logger.Debug(e, $"Skipping unsupported Wwise trigger map {identity}");
            }
        }
        if (bundleOnly) return bundleEventMappings = mappings;
        return eventMappings = mappings;
    }

    private static WwiseAudioSourceKind GuessSourceKind(string sourcePath)
    {
        var tokens = sourcePath.Replace('\\', '/').Split(['/', '_', '-', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Any(token => token.Equals("sfx", StringComparison.OrdinalIgnoreCase)
            || token.Equals("se", StringComparison.OrdinalIgnoreCase)
            || token.Equals("ui", StringComparison.OrdinalIgnoreCase)
            || (token.StartsWith("wp", StringComparison.OrdinalIgnoreCase)
                && token.Length > 2
                && token.AsSpan(2).ToString().All(char.IsDigit)))) return WwiseAudioSourceKind.Sfx;
        if (tokens.Any(token => token.Equals("voice", StringComparison.OrdinalIgnoreCase)
            || token.Equals("vo", StringComparison.OrdinalIgnoreCase)
            || token.Equals("v", StringComparison.OrdinalIgnoreCase)
            || token.Equals("effort", StringComparison.OrdinalIgnoreCase)
            || token.Equals("dialogue", StringComparison.OrdinalIgnoreCase)
            || token.EndsWith("voice", StringComparison.OrdinalIgnoreCase))) return WwiseAudioSourceKind.Voice;
        return WwiseAudioSourceKind.Other;
    }

    private IEnumerable<FileHandle> GetMappingFiles(bool bundleOnly = false)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!bundleOnly) {
            foreach (var handle in workspace.ResourceManager.GetOpenFiles()) {
                if (IsMappingFormat(handle.Format.format) && seen.Add(handle.TargetPath ?? handle.Filepath)) yield return handle;
            }
        }
        foreach (var target in workspace.ResourceManager.GetBundleFilesByFormats(
            KnownFileFormats.EventList, KnownFileFormats.UserData, KnownFileFormats.WwiseAudioRSZ)) {
            if (!seen.Add(target)) continue;
            if (workspace.ResourceManager.TryResolveGameFile(target, out var handle)) yield return handle;
        }
    }

    private static bool IsMappingFormat(KnownFileFormats format)
        => format is KnownFileFormats.EventList or KnownFileFormats.UserData or KnownFileFormats.WwiseAudioRSZ;

    private static IEnumerable<RSZFile> GetRszFiles(FileHandle handle)
    {
        if (handle.Format.format == KnownFileFormats.WwiseAudioRSZ) {
            yield return handle.GetFile<RSZFile>();
        } else if (handle.Format.format == KnownFileFormats.UserData) {
            var userFile = handle.GetFile<UserFile>();
            yield return userFile.RSZ;
        }
    }

    private static void AddRszMappings(Dictionary<uint, List<EventLink>> mappings, RSZFile rsz, EventLink source)
    {
        foreach (var instance in rsz.InstanceList) {
            if (instance == RszInstance.NULL || instance.Values.Length == 0) continue;
            var triggerIndex = -1;
            var eventIndex = -1;
            var triggerArrayIndex = -1;
            var eventArrayIndex = -1;
            for (var i = 0; i < instance.Fields.Length && i < instance.Values.Length; i++) {
                var name = NormalizeFieldName(instance.Fields[i].name);
                if (name.Contains("trigger", StringComparison.Ordinal) && name.Contains("id", StringComparison.Ordinal)) {
                    if (instance.Values[i] is IEnumerable and not string) triggerArrayIndex = i;
                    else triggerIndex = i;
                } else if (name.Contains("event", StringComparison.Ordinal) && name.Contains("id", StringComparison.Ordinal)) {
                    if (instance.Values[i] is IEnumerable and not string) eventArrayIndex = i;
                    else eventIndex = i;
                }
            }

            if (triggerIndex >= 0 && eventIndex >= 0
                && TryGetTriggerId(instance.Values[triggerIndex], out var triggerId)
                && TryGetUInt32(instance.Values[eventIndex], out var singleEventId)) {
                AddMapping(mappings, triggerId, source with { EventId = singleEventId });
            }
            if (triggerArrayIndex >= 0 && eventArrayIndex >= 0
                && instance.Values[triggerArrayIndex] is IEnumerable triggerValues
                && instance.Values[eventArrayIndex] is IEnumerable eventValues) {
                var triggers = triggerValues.Cast<object?>().ToArray();
                var events = eventValues.Cast<object?>().ToArray();
                for (var i = 0; i < Math.Min(triggers.Length, events.Length); i++) {
                    if (TryGetTriggerId(triggers[i], out var trigger) && TryGetUInt32(events[i], out var eventId)) {
                        AddMapping(mappings, trigger, source with { EventId = eventId });
                    }
                }
            }
        }
    }

    private static string NormalizeFieldName(string name)
        => new(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static void AddMapping(Dictionary<uint, List<EventLink>> mappings, uint triggerId, EventLink link)
    {
        if (!mappings.TryGetValue(triggerId, out var links)) mappings[triggerId] = links = [];
        if (!links.Contains(link)) links.Add(link);
    }

    private List<TriggerEvent> ReadAnimationTriggers(
        MotFile motion,
        Dictionary<uint, List<EventLink>> mappings,
        WwiseAnimationAudioMode mode,
        IReadOnlyDictionary<string, WwiseSourceMixProfile> sourceProfiles)
    {
        var result = new List<TriggerEvent>();
        var seenOccurrences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var clip in motion.Clips) {
            foreach (var root in clip.ClipEntry.Tracks) {
                var pending = new Stack<ClipTrack>();
                pending.Push(root);
                while (pending.Count > 0) {
                    var track = pending.Pop();
                    foreach (var child in track.ChildTracks) pending.Push(child);
                    foreach (var property in track.Properties) {
                        if (!IsTriggerIdProperty(property.Info.FunctionName) || property.Keys == null) continue;
                        foreach (var key in property.Keys) {
                            if (key is not NoHermiteKey valueKey || !TryGetKeyTriggerIds(property.Info.DataType, valueKey.Value, out var triggerIds)) continue;
                            foreach (var triggerId in triggerIds) {
                                if (!mappings.TryGetValue(triggerId, out var links)) continue;
                                var link = links.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.BankPath)) ?? links[0];
                                var profile = sourceProfiles.TryGetValue(link.SourceId, out var configuredProfile)
                                    ? configuredProfile
                                    : new WwiseSourceMixProfile(link.DefaultKind, 0.5f);
                                if (!IncludeSourceKind(mode, profile.Kind)) continue;
                                var bankPath = FindBankPathForEvent(link.BankPath, link.EventId);
                                if (string.IsNullOrWhiteSpace(bankPath)) continue;
                                var occurrenceKey = $"{key.frame:R}|{link.EventId}|{bankPath}";
                                if (!seenOccurrences.Add(occurrenceKey)) break;
                                result.Add(new TriggerEvent(
                                    key.frame,
                                    triggerId,
                                    link.EventId,
                                    bankPath,
                                    valueKey.Value?.ToString() ?? triggerId.ToString(),
                                    link.SourceId,
                                    profile.Kind,
                                    Math.Clamp(profile.Gain, 0f, 1f)));
                                break;
                            }
                        }
                    }
                }
            }
        }
        return result.OrderBy(item => item.Frame).ToList();
    }

    private static bool IncludeSourceKind(WwiseAnimationAudioMode mode, WwiseAudioSourceKind kind)
        => mode switch {
            WwiseAnimationAudioMode.VoiceOnly => kind == WwiseAudioSourceKind.Voice,
            WwiseAnimationAudioMode.SfxOnly => kind == WwiseAudioSourceKind.Sfx,
            _ => true,
        };

    private static bool TryGetKeyTriggerIds(PropertyType type, object? value, out uint[] triggerIds)
    {
        triggerIds = [];
        if (type is PropertyType.Str16 or PropertyType.Str8 or PropertyType.Asset or PropertyType.Enum) {
            if (value is string name && !string.IsNullOrWhiteSpace(name)) {
                triggerIds = [MurMur3HashUtils.GetHash(name)];
                return true;
            }
            return false;
        }
        if (type == PropertyType.U32 && TryGetUInt32(value, out var uintValue)) {
            triggerIds = [uintValue];
            return true;
        }
        if (type == PropertyType.S32 && value is int signedValue) {
            triggerIds = [unchecked((uint)signedValue)];
            return true;
        }
        if (type == PropertyType.S16 && value is short shortValue) {
            triggerIds = [unchecked((uint)shortValue), unchecked((ushort)shortValue)];
            return true;
        }
        if (type == PropertyType.U16 && value is ushort ushortValue) {
            triggerIds = [ushortValue];
            return true;
        }
        if (type == PropertyType.S8 && value is sbyte sbyteValue) {
            triggerIds = [unchecked((uint)sbyteValue), unchecked((byte)sbyteValue)];
            return true;
        }
        if (type == PropertyType.U8 && value is byte byteValue) {
            triggerIds = [byteValue];
            return true;
        }
        return false;
    }

    private static bool TryGetTriggerId(object? value, out uint id)
    {
        if (value is string name && !string.IsNullOrWhiteSpace(name)) {
            id = MurMur3HashUtils.GetHash(name);
            return true;
        }
        return TryGetUInt32(value, out id);
    }

    private static bool TryGetUInt32(object? value, out uint id)
    {
        try {
            switch (value) {
                case uint u: id = u; return true;
                case int i when i >= 0: id = (uint)i; return true;
                case int i: id = unchecked((uint)i); return true;
                case ushort u: id = u; return true;
                case short s: id = unchecked((ushort)s); return true;
                case byte b: id = b; return true;
                case sbyte b: id = unchecked((byte)b); return true;
                case ulong ul when ul <= uint.MaxValue: id = (uint)ul; return true;
                case long l when l >= 0 && l <= uint.MaxValue: id = (uint)l; return true;
                case string s when uint.TryParse(s, out var parsed): id = parsed; return true;
                default: id = 0; return false;
            }
        } catch {
            id = 0;
            return false;
        }
    }

    private string? FindBankPathForEvent(uint eventId)
    {
        foreach (var handle in workspace.ResourceManager.GetOpenFiles()) {
            if (handle.Format.format == KnownFileFormats.SoundBank && ContainsEvent(handle, eventId)) return handle.TargetPath ?? handle.Filepath;
        }
        foreach (var target in workspace.ResourceManager.GetBundleFilesByFormats(KnownFileFormats.SoundBank)) {
            var handle = ResolveFile(target);
            if (handle != null && ContainsEvent(handle, eventId)) return handle.TargetPath ?? target;
        }
        return null;
    }

    private string? FindBankPathForEvent(string? preferredPath, uint eventId)
    {
        var cacheKey = $"{eventId}|{preferredPath}";
        if (eventBankPathCache.TryGetValue(cacheKey, out var cachedPath)) return cachedPath;

        if (!string.IsNullOrWhiteSpace(preferredPath)) {
            var preferredHandle = ResolveFile(preferredPath);
            if (preferredHandle != null && ContainsEvent(preferredHandle, eventId)) {
                var resolvedPath = preferredHandle.TargetPath ?? preferredPath;
                eventBankPathCache[cacheKey] = resolvedPath;
                return resolvedPath;
            }
        }

        var matchingPath = FindBankPathForEvent(eventId);
        var result = matchingPath ?? preferredPath;
        eventBankPathCache[cacheKey] = result;
        return result;
    }

    private static bool ContainsEvent(FileHandle handle, uint eventId)
    {
        try {
            lock (handle.Stream) {
                var position = handle.Stream.CanSeek ? handle.Stream.Position : 0;
                try {
                    if (!WwiseAudioContainer.TryDetect(handle.Stream, out var type) || type != WwiseContainerType.SoundBank) return false;
                    var container = WwiseAudioContainer.Read(handle.Stream);
                    return container.HircObjectsById.TryGetValue(eventId, out var hirc)
                        && hirc.Type.Contains("Event", StringComparison.OrdinalIgnoreCase);
                } finally {
                    if (handle.Stream.CanSeek) handle.Stream.Position = position;
                }
            }
        } catch { return false; }
    }

    private FileHandle? ResolveFile(string path)
    {
        if (resolvedFiles.TryGetValue(path, out var cached)) return cached;
        if (workspace.ResourceManager.TryResolveGameFile(path, out var handle)) {
            resolvedFiles[path] = handle;
            return handle;
        }

        // Wwise trigger maps often use virtual bank paths such as @Sound/Wwise/foo.bnk,
        // while Bundle resources are stored under paths such as natives/x64/sound/wwise/foo.bnk.
        // If the virtual path cannot be resolved directly, match its exact filename in the active Bundle.
        var bundle = workspace.CurrentBundle;
        var filename = Path.GetFileName(path.Replace('\\', '/'));
        if (!string.IsNullOrWhiteSpace(filename) && bundle?.HasFiles == true) {
            foreach (var target in workspace.ResourceManager.GetBundleFilesByFormats(KnownFileFormats.SoundBank)) {
                if (!string.Equals(Path.GetFileName(target.Replace('\\', '/')), filename, StringComparison.OrdinalIgnoreCase)) continue;
                if (!bundle.TryFindResource(target, out _, out var localPath)) continue;
                var bundleFilePath = workspace.BundleManager.ResolvePathToBundleFile(bundle, localPath);
                if (!workspace.ResourceManager.TryGetOrLoadFile(bundleFilePath, out var bundleHandle)) continue;
                if (!bundleHandle.IsInBundle(workspace, bundle)) continue;

                resolvedFiles[path] = bundleHandle;
                resolvedFiles[target] = bundleHandle;
                return bundleHandle;
            }
        }

        // Clean Wwise filenames (foo.bnk/foo.pck) may be opened as external files without
        // game-specific suffixes. Animation preview resolves the WEL path again, so make
        // already-open files available here as well as in the standalone bank editor.
        var openWwiseFiles = workspace.ResourceManager.GetOpenFiles()
            .Where(openHandle => openHandle.Format.format is KnownFileFormats.SoundBank or KnownFileFormats.SoundPackage)
            .Distinct()
            .ToArray();
        var exactOpenMatch = openWwiseFiles.FirstOrDefault(openHandle =>
            PathMatches(path, openHandle.TargetPath) || PathMatches(path, openHandle.Filepath));
        if (exactOpenMatch != null) {
            resolvedFiles[path] = exactOpenMatch;
            if (!string.IsNullOrWhiteSpace(exactOpenMatch.TargetPath)) resolvedFiles[exactOpenMatch.TargetPath] = exactOpenMatch;
            return exactOpenMatch;
        }

        var filenameMatches = openWwiseFiles
            .Where(openHandle => string.Equals(
                Path.GetFileName((openHandle.TargetPath ?? openHandle.Filepath).Replace('\\', '/')),
                filename,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (filenameMatches.Length == 1) {
            resolvedFiles[path] = filenameMatches[0];
            if (!string.IsNullOrWhiteSpace(filenameMatches[0].TargetPath)) resolvedFiles[filenameMatches[0].TargetPath] = filenameMatches[0];
            return filenameMatches[0];
        }

        return null;
    }

    private static bool PathMatches(string path, string? candidate)
        => !string.IsNullOrWhiteSpace(candidate)
            && string.Equals(path.Replace('\\', '/'), candidate.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private FileHandle? ResolveCompanionMediaBank(FileHandle logicBank)
    {
        var logicPath = logicBank.TargetPath ?? logicBank.Filepath;
        foreach (var handle in workspace.ResourceManager.GetOpenFiles()) {
            if (!ReferenceEquals(handle, logicBank) && IsMediaBank(handle)
                && IsAllowedCompanionForLogicBank(handle, logicBank)
                && string.Equals(Path.GetDirectoryName(handle.TargetPath ?? handle.Filepath), Path.GetDirectoryName(logicPath), StringComparison.OrdinalIgnoreCase)) return handle;
        }
        var candidatePath = MakeCompanionBankPath(logicPath);
        if (candidatePath != null) {
            var candidate = ResolveFile(candidatePath);
            if (candidate != null && IsMediaBank(candidate) && IsAllowedCompanionForLogicBank(candidate, logicBank)) return candidate;
        }
        var logicStem = GetWwiseStem(logicPath, ".bnk", ".sbnk");
        if (!string.IsNullOrWhiteSpace(logicStem)) {
            foreach (var target in workspace.ResourceManager.GetBundleFilesByFormats(KnownFileFormats.SoundBank)) {
                if (!FileNameHasWwiseStem(target, logicStem + "_media", ".bnk", ".sbnk")) continue;
                var candidate = ResolveFile(target);
                if (candidate != null && IsMediaBank(candidate) && IsAllowedCompanionForLogicBank(candidate, logicBank)) return candidate;
            }
        }
        return null;
    }

    private static string? MakeCompanionBankPath(string logicPath)
    {
        var filename = Path.GetFileName(logicPath);
        var suffixIndex = filename.IndexOf(".sbnk", StringComparison.OrdinalIgnoreCase);
        if (suffixIndex < 0) suffixIndex = filename.IndexOf(".bnk", StringComparison.OrdinalIgnoreCase);
        if (suffixIndex < 0) return null;
        var prefix = filename[..suffixIndex];
        if (prefix.EndsWith("_media", StringComparison.OrdinalIgnoreCase)) return null;
        return Path.Combine(Path.GetDirectoryName(logicPath) ?? "", prefix + "_media" + filename[suffixIndex..]);
    }

    private static bool IsMediaBank(FileHandle handle)
    {
        try {
            lock (handle.Stream) {
                var position = handle.Stream.CanSeek ? handle.Stream.Position : 0;
                try {
                    if (!WwiseAudioContainer.TryDetect(handle.Stream, out var type) || type != WwiseContainerType.SoundBank) return false;
                    var container = WwiseAudioContainer.Read(handle.Stream);
                    return container.HasMediaIndex && !container.HasHircChunk;
                } finally {
                    if (handle.Stream.CanSeek) handle.Stream.Position = position;
                }
            }
        } catch { return false; }
    }

    private FileHandle? ResolveCompanionPackage(string bankPath, FileHandle logicBank)
    {
        var stem = GetWwiseStem(bankPath, ".bnk", ".sbnk");
        if (string.IsNullOrWhiteSpace(stem)) return null;
        var filename = Path.GetFileName(bankPath);
        var marker = filename.IndexOf(".bnk", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) marker = filename.IndexOf(".sbnk", StringComparison.OrdinalIgnoreCase);
        if (marker >= 0) {
            var candidatePath = Path.Combine(Path.GetDirectoryName(bankPath) ?? "", filename[..marker] + ".pck");
            var candidate = ResolveFile(candidatePath);
            if (candidate?.Format.format == KnownFileFormats.SoundPackage && IsAllowedCompanionForLogicBank(candidate, logicBank)) return candidate;
        }
        foreach (var target in workspace.ResourceManager.GetBundleFilesByFormats(KnownFileFormats.SoundPackage)) {
            if (!FileNameHasWwiseStem(target, stem, ".pck")) continue;
            var candidate = ResolveFile(target);
            if (candidate?.Format.format == KnownFileFormats.SoundPackage && IsAllowedCompanionForLogicBank(candidate, logicBank)) return candidate;
        }
        foreach (var handle in workspace.ResourceManager.GetOpenFiles()) {
            if (handle.Format.format == KnownFileFormats.SoundPackage
                && IsAllowedCompanionForLogicBank(handle, logicBank)
                && FileNameHasWwiseStem(handle.TargetPath ?? handle.Filepath, stem, ".pck")) return handle;
        }
        return null;
    }

    private bool IsAllowedCompanionForLogicBank(FileHandle mediaHandle, FileHandle logicBank)
    {
        var activeBundle = workspace.CurrentBundle;
        if (activeBundle == null || !logicBank.IsInBundle(workspace, activeBundle)) return true;
        if (mediaHandle.IsInBundle(workspace, activeBundle)) return true;
        return mediaHandle.HandleType == FileHandleType.Disk && !IsInsideGameDirectory(mediaHandle.Filepath);
    }

    private bool IsInsideGameDirectory(string path)
    {
        try {
            var gameRoot = Path.GetFullPath(workspace.Env.Config.GamePath).NormalizeFilepath().TrimEnd('/') + "/";
            var fullPath = Path.GetFullPath(path).NormalizeFilepath();
            return fullPath.StartsWith(gameRoot, StringComparison.OrdinalIgnoreCase);
        } catch {
            return false;
        }
    }

    private static string? GetWwiseStem(string path, params string[] markers)
    {
        var filename = Path.GetFileName(path);
        var markerIndex = markers.Select(marker => filename.IndexOf(marker, StringComparison.OrdinalIgnoreCase)).Where(index => index >= 0).DefaultIfEmpty(-1).Min();
        return markerIndex < 0 ? null : filename[..markerIndex];
    }

    private static bool FileNameHasWwiseStem(string path, string stem, params string[] markers)
    {
        var filename = Path.GetFileName(path);
        foreach (var marker in markers) {
            var markerIndex = filename.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex >= 0 && string.Equals(filename[..markerIndex], stem, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private string[] ChooseEventVariants(IReadOnlyList<TriggerEvent> events)
    {
        var selectedPaths = new string[checked(events.Count * MixCycleCount)];
        var lastForThisTimeline = new Dictionary<string, int>(lastVariantByEvent, StringComparer.OrdinalIgnoreCase);
        for (var cycle = 0; cycle < MixCycleCount; cycle++) {
            for (var eventIndex = 0; eventIndex < events.Count; eventIndex++) {
                var item = events[eventIndex];
                var key = MakeEventCacheKey(item.EventId, item.BankPath);
                if (!decodedEvents.TryGetValue(key, out var variants) || variants.Length == 0) throw new FileNotFoundException($"No decoded variants exist for Event {item.EventId}.");
                var previous = lastForThisTimeline.TryGetValue(key, out var last) ? last : -1;
                var variant = Random.Shared.Next(variants.Length);
                if (variants.Length > 1 && variant == previous) variant = (variant + 1 + Random.Shared.Next(variants.Length - 1)) % variants.Length;
                selectedPaths[cycle * events.Count + eventIndex] = variants[variant];
                lastForThisTimeline[key] = variant;
                lastVariantByEvent[key] = variant;
            }
        }
        return selectedPaths;
    }

    private void WriteMixedTimeline(
        string outputPath,
        MotFile motion,
        float frameRate,
        float speed,
        float startFrame,
        IReadOnlyList<TriggerEvent> events,
        IReadOnlyList<string> chosenVariants,
        CancellationToken token)
    {
        var animationFrames = Math.Max(1, motion.Header.frameCount);
        var cycleFrames = Math.Max(1, (int)Math.Ceiling(animationFrames / frameRate / speed * MixSampleRate));
        var totalFrames = checked(cycleFrames * MixCycleCount);
        if (totalFrames > MixSampleRate * 60 * 30) throw new InvalidOperationException("Animation audio preview is limited to 30 minutes.");
        var mixed = new int[checked(totalFrames * MixChannels)];
        var schedule = new List<(TriggerEvent Event, string AudioPath, int StartFrame)>(checked(events.Count * MixCycleCount));
        for (var cycle = 0; cycle < MixCycleCount; cycle++) {
            for (var eventIndex = 0; eventIndex < events.Count; eventIndex++) {
                var item = events[eventIndex];
                var audioPath = chosenVariants[cycle * events.Count + eventIndex];
                var relativeAnimationFrame = (item.Frame - startFrame) % animationFrames;
                if (relativeAnimationFrame < 0) relativeAnimationFrame += animationFrames;
                var destinationStart = cycle * cycleFrames + (int)Math.Round(relativeAnimationFrame / frameRate / speed * MixSampleRate);
                schedule.Add((item, audioPath, destinationStart));
            }
        }

        schedule.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));
        var activeUntilByEvent = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var scheduled in schedule) {
            token.ThrowIfCancellationRequested();
            var item = scheduled.Event;
            var eventKey = MakeEventCacheKey(item.EventId, item.BankPath);
            if (activeUntilByEvent.TryGetValue(eventKey, out var activeUntil) && scheduled.StartFrame < activeUntil) continue;
            if (!File.Exists(scheduled.AudioPath)) throw new FileNotFoundException($"The decoded audio for Event {item.EventId} is unavailable.");
            var wave = ReadWave(scheduled.AudioPath);
            var stereo = ConvertToStereo(wave, MixSampleRate);
            var sourceFrames = Math.Min(stereo.Length / MixChannels, totalFrames - scheduled.StartFrame);
            activeUntilByEvent[eventKey] = scheduled.StartFrame + sourceFrames;
            for (var sourceFrame = 0; sourceFrame < sourceFrames; sourceFrame++) {
                    var destinationFrame = scheduled.StartFrame + sourceFrame;
                    var sourceOffset = sourceFrame * MixChannels;
                    var destinationOffset = destinationFrame * MixChannels;
                    mixed[destinationOffset] += (int)Math.Round(stereo[sourceOffset] * item.Gain);
                    mixed[destinationOffset + 1] += (int)Math.Round(stereo[sourceOffset + 1] * item.Gain);
            }
        }

        using var stream = File.Create(outputPath);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        var dataSize = checked(totalFrames * MixChannels * sizeof(short));
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write((uint)(36 + dataSize));
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16u);
        writer.Write((ushort)1);
        writer.Write((ushort)MixChannels);
        writer.Write((uint)MixSampleRate);
        writer.Write((uint)(MixSampleRate * MixChannels * sizeof(short)));
        writer.Write((ushort)(MixChannels * sizeof(short)));
        writer.Write((ushort)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write((uint)dataSize);
        foreach (var sample in mixed) writer.Write((short)Math.Clamp(sample, short.MinValue, short.MaxValue));
    }

    private static int ComputeSignature(
        MotFile motion,
        float frameRate,
        float speed,
        float startFrame,
        WwiseAnimationAudioMode mode,
        IReadOnlyList<TriggerEvent> events,
        IReadOnlyList<string> chosenVariants)
    {
        var hash = new HashCode();
        hash.Add(motion.Name, StringComparer.OrdinalIgnoreCase);
        hash.Add(frameRate);
        hash.Add(speed);
        hash.Add(startFrame);
        hash.Add(mode);
        hash.Add(motion.Header.frameCount);
        for (var index = 0; index < events.Count; index++) {
            var item = events[index];
            hash.Add(item.Frame);
            hash.Add(item.TriggerId);
            hash.Add(item.EventId);
            hash.Add(item.BankPath, StringComparer.OrdinalIgnoreCase);
            hash.Add(item.SourceId, StringComparer.OrdinalIgnoreCase);
            hash.Add(item.SourceKind);
            hash.Add(item.Gain);
            hash.Add(chosenVariants[index], StringComparer.OrdinalIgnoreCase);
        }
        return hash.ToHashCode();
    }

    private static PcmWave ReadWave(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
        if (new string(reader.ReadChars(4)) != "RIFF") throw new InvalidDataException("Event preview is not a WAV file.");
        var riffSize = reader.ReadUInt32();
        if (new string(reader.ReadChars(4)) != "WAVE") throw new InvalidDataException("Event preview has no WAVE header.");
        var scanEnd = Math.Min(stream.Length, 8L + riffSize);
        ushort format = 0, channels = 0, bits = 0;
        var sampleRate = 0;
        long dataStart = -1;
        uint dataSize = 0;
        while (stream.Position + 8 <= scanEnd) {
            var chunk = new string(reader.ReadChars(4));
            var size = reader.ReadUInt32();
            var start = stream.Position;
            if (size > scanEnd - start) throw new InvalidDataException("Event WAV chunk is truncated.");
            if (chunk == "fmt " && size >= 16) {
                format = reader.ReadUInt16();
                channels = reader.ReadUInt16();
                sampleRate = checked((int)reader.ReadUInt32());
                _ = reader.ReadUInt32();
                _ = reader.ReadUInt16();
                bits = reader.ReadUInt16();
            } else if (chunk == "data") {
                dataStart = start;
                dataSize = size;
            }
            stream.Position = start + size + (size & 1);
        }
        if (format != 1 || bits != 16 || channels == 0 || sampleRate <= 0 || dataStart < 0) throw new InvalidDataException("vgmstream output must be 16-bit PCM WAV.");
        stream.Position = dataStart;
        var samples = new short[dataSize / sizeof(short)];
        for (var i = 0; i < samples.Length; i++) samples[i] = reader.ReadInt16();
        return new PcmWave(sampleRate, channels, samples);
    }

    private static short[] ConvertToStereo(PcmWave wave, int targetRate)
    {
        var targetFrames = Math.Max(1, (int)Math.Ceiling((double)wave.FrameCount * targetRate / wave.SampleRate));
        var output = new short[checked(targetFrames * MixChannels)];
        for (var frame = 0; frame < targetFrames; frame++) {
            var position = (double)frame * wave.SampleRate / targetRate;
            var first = Math.Min(wave.FrameCount - 1, (int)position);
            var second = Math.Min(wave.FrameCount - 1, first + 1);
            var fraction = position - first;
            for (var channel = 0; channel < MixChannels; channel++) {
                var sourceChannel = wave.Channels == 1 ? 0 : Math.Min(channel, wave.Channels - 1);
                var a = wave.Samples[first * wave.Channels + sourceChannel];
                var b = wave.Samples[second * wave.Channels + sourceChannel];
                output[frame * MixChannels + channel] = (short)Math.Clamp((int)Math.Round(a + (b - a) * fraction), short.MinValue, short.MaxValue);
            }
        }
        return output;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Stop();
        foreach (var editor in bankEditors.Values) editor.Dispose();
        bankEditors.Clear();
        if (Directory.Exists(cacheDirectory)) {
            try { Directory.Delete(cacheDirectory, recursive: true); } catch { }
        }
    }

    private string MakeEventCacheKey(uint eventId, string bankPath) => eventId + "|" + bankPath;
}
