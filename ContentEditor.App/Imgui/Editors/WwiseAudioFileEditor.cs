using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ContentEditor;
using ContentEditor.App.Windowing;
using ContentPatcher;
using ReeLib;

namespace ContentEditor.App.ImguiHandling;

public sealed class WwiseAudioFileEditor : FileEditor, IWorkspaceContainer
{
    private static readonly object pendingEventSearchLock = new();
    private static uint? pendingEventSearchId;
    private static bool pendingEventAutoPlay;
    private static readonly Regex WwiseMediaIdRegex = new(@"(?:##|/)(?<id>\d+)\.wem\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex WwiseDurationRegex = new(@"play duration:\s*\d+\s*samples\s*\((?<minutes>\d+):(?<seconds>\d+(?:\.\d+)?)\s+seconds\)", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex WwiseEncodingRegex = new(@"^encoding:\s*(?<encoding>.+)$", RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly object streamLock = new();
    private readonly object stateLock = new();
    private readonly WwiseAudioContainer? container;
    private readonly string? parseError;
    private readonly ContentWorkspace workspace;
    private readonly List<(FileHandle Handle, Dictionary<uint, WwiseHircObject> Objects)> linkedSoundBankCache = [];
    private readonly bool isBgmBank;
    private string decoderPath;
    private string wwiserPath;
    private string? namesPath;
    private string? companionMediaBankPath;
    private FileHandle? companionMediaBankHandle;
    private FileHandle? companionMediaPackageHandle;
    private string filter = "";
    private string eventFilter = "";
    private string status = "";
    private int selectedIndex = -1;
    private uint? selectedEventId;
    private string[] eventPreviewVariants = [];
    private string[] eventPreviewVariantSourceIds = [];
    private bool[] eventPreviewVariantUsesPck = [];
    private uint? eventPreviewForId;
    private int selectedEventPreviewVariant;
    private bool eventPreviewBusy;
    private TaskCompletionSource<string[]>? eventPreviewBuildCompletion;
    private bool autoPlaySelectedEvent;
    private bool durationScanBusy;
    private int durationScanCompleted;
    private int durationScanTotal;
    private CancellationTokenSource? durationScanCancellation;
    private readonly Dictionary<int, double?> mediaDurations = new();
    private readonly HashSet<int> mediaDurationScanned = new();
    private readonly HashSet<int> selectedEntryIndices = new();
    private bool sourceEditorOpen;
    private int sourceEditorEntryIndex = -1;
    private string sourceEditorStatus = "";
    private float[] sourceEditorWaveform = [];
    private double sourceEditorDuration;
    private int sourceEditorSampleRate;
    private int sourceEditorChannels;
    private string sourceEditorFormat = "";
    private CancellationTokenSource? sourceEditorCancellation;
    private int sourceEditorGeneration;
    private string detectedBankFormat = "Reading…";
    private float previewVolumePercent = 50f;
    private int formatScanGeneration;
    private bool formatScanStarted;
    private int previewGeneration;
    private CancellationTokenSource? previewCancellation;
    private Process? activeDecoder;
    private string? activePreviewDirectory;

    public ContentWorkspace Workspace => workspace;
    public override string HandlerName => "Wwise audio";

    protected override bool CanSave => false;
    protected override bool IsRevertable => false;

    private WwiseAudioFileEditor(ContentWorkspace env, FileHandle file) : base(file)
    {
        workspace = env;
        isBgmBank = Path.GetFileNameWithoutExtension(file.Filepath).Contains("bgm", StringComparison.OrdinalIgnoreCase);
        decoderPath = AppConfig.Instance.VgmstreamCliPath.Get() ?? FindDefaultDecoderPath();
        var configuredWwiserPath = AppConfig.Instance.WwiserPath.Get();
        wwiserPath = string.IsNullOrWhiteSpace(configuredWwiserPath) ? FindDefaultWwiserPath() : configuredWwiserPath;
        var game = env.Env.Config.Game;
        var configuredNamesPath = AppConfig.Instance.GetGameWwiseNamesPath(game);
        string? adjacentNamesPath = null;
        if (file.HandleType == FileHandleType.Disk && Path.IsPathFullyQualified(file.Filepath)) {
            var adjacentPath = Path.Combine(Path.GetDirectoryName(file.Filepath) ?? "", "wwnames.txt");
            if (File.Exists(adjacentPath)) adjacentNamesPath = adjacentPath;
        }
        var configuredNamesExist = !string.IsNullOrWhiteSpace(configuredNamesPath) && File.Exists(configuredNamesPath);
        var wwiseGameNamesPath = !string.IsNullOrWhiteSpace(wwiserPath)
            ? Path.Combine(Path.GetDirectoryName(wwiserPath) ?? "", game.name, "wwnames.txt")
            : "";
        var hasWwiseGameNames = File.Exists(wwiseGameNamesPath);
        namesPath = !string.IsNullOrWhiteSpace(adjacentNamesPath) ? adjacentNamesPath
            : configuredNamesExist ? configuredNamesPath
            : hasWwiseGameNames ? wwiseGameNamesPath
            : configuredNamesPath;
        if (!string.IsNullOrWhiteSpace(namesPath) && File.Exists(namesPath) && !configuredNamesExist) {
            AppConfig.Instance.SetGameWwiseNamesPath(game, namesPath);
        }
        lock (pendingEventSearchLock) {
            if (pendingEventSearchId is uint eventId) {
                pendingEventSearchId = null;
                eventFilter = eventId.ToString();
                filter = "";
                selectedEventId = eventId;
                autoPlaySelectedEvent = pendingEventAutoPlay;
            }
            pendingEventAutoPlay = false;
        }
        try {
            container = WwiseAudioContainer.Read(file.Stream);
            if (container.HasHircChunk) {
                var matchingMediaBankPath = FindCompanionBankPath(isMediaOnlyBank: false);
                if (matchingMediaBankPath != null && IsSoundBankFile(matchingMediaBankPath)) {
                    companionMediaBankPath = matchingMediaBankPath;
                }
            }
            StartBankFormatDetection();
        } catch (Exception e) {
            parseError = e.Message;
        }
    }

    public static bool TryCreate(ContentWorkspace env, FileHandle file, out WwiseAudioFileEditor? editor)
    {
        editor = null;
        if (!WwiseAudioContainer.TryDetect(file.Stream, out _)) return false;
        editor = new WwiseAudioFileEditor(env, file);
        return true;
    }

    public static bool TryOpenBankAndSearchEvent(ContentWorkspace workspace, string bankPath, uint eventId, out string? error, bool autoPlay = false)
    {
        error = null;
        var window = EditorWindow.CurrentWindow;
        if (window == null) {
            error = "No REE Content Editor window is active.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(bankPath)) {
            error = "This event list does not specify a sound bank.";
            return false;
        }
        if (!ResourcePathPicker.TryResolveResourcePath(workspace, bankPath, [KnownFileFormats.SoundBank], out var file)) {
            error = $"Could not open linked sound bank: {bankPath}";
            return false;
        }
        if (!WwiseAudioContainer.TryDetect(file.Stream, out var type) || type != WwiseContainerType.SoundBank) {
            workspace.ResourceManager.CloseFile(file);
            error = $"The linked path is not a readable Wwise sound bank: {bankPath}";
            return false;
        }

        lock (pendingEventSearchLock) {
            pendingEventSearchId = eventId;
            pendingEventAutoPlay = autoPlay;
        }
        window.AddFileEditor(file);
        return true;
    }

    protected override void DrawFileContents()
    {
        if (parseError != null || container == null) {
            ImGui.TextWrapped("Could not read this Wwise file: " + (parseError ?? "unknown error"));
            return;
        }

        var isMediaOnlyBank = container.Type == WwiseContainerType.SoundBank && container.HasMediaIndex && !container.HasHircChunk;
        ImGui.Text(container.Type == WwiseContainerType.Package
            ? $"PCK version: {container.Version}"
            : GetSoundBankVersionLabel(container.Version));
        if (container.Type == WwiseContainerType.SoundBank) {
            var language = container.LanguageName;
            if (!string.IsNullOrWhiteSpace(language) && !language.Equals("SFX", StringComparison.OrdinalIgnoreCase)) {
                ImGui.Text($"Language={language}");
            }
        }
        if (container.Entries.Any(entry => entry.Type != WwiseAudioEntryType.EmbeddedBank) || container.HasHircChunk) {
            ImGui.Text("Format=" + GetBankFormat());
        }

        DrawSourceEditorWindow();

        if (container.Type == WwiseContainerType.SoundBank && container.HasHircChunk && container.Entries.Count == 0) {
            ImGui.Text(companionMediaBankPath != null
                ? $"Logic bank · Event media: {Path.GetFileName(companionMediaBankPath)}"
                : "Logic bank · audio is in the paired media bank or PCK.");
            DrawOpenWwiseFilesButton();
            ImGui.SameLine();
            ShowCompanionBankButtons(isMediaOnlyBank: false);
        } else if (isMediaOnlyBank) {
            ImGui.Text("Media bank · events and playback logic are in the paired bank.");
            DrawOpenWwiseFilesButton();
            ImGui.SameLine();
            ShowCompanionBankButtons(isMediaOnlyBank: true);
        } else if (container.Type == WwiseContainerType.SoundBank) {
            ImGui.Text("Embedded bank media may be prefetch; full streams can be in the PCK.");
            DrawOpenWwiseFilesButton();
            ImGui.SameLine();
            ShowCompanionBankButtons(isMediaOnlyBank: false);
        } else {
            DrawOpenWwiseFilesButton();
        }

        if (container.Type is WwiseContainerType.SoundBank or WwiseContainerType.Package) {
            ImGui.Text("Preview volume");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(200 * UI.UIScale);
            ImGui.SliderFloat($"##WwisePreviewVolume{GetHashCode()}", ref previewVolumePercent, 0f, 100f, "%.0f%%");
            ImGui.SameLine();
            if (ImGui.SmallButton($"Reset##WwisePreviewVolumeReset{GetHashCode()}")) previewVolumePercent = 50f;
        }

        if (container.HasHircChunk) {
            DrawEventBrowser();
        }
        if (container.Entries.Count == 0) {
            ImGui.TextWrapped(GetStatus());
            return;
        }

        if (ImGui.InputTextWithHint("##WwiseMediaFilter", "Filter ID / name / type", ref filter, 128)) selectedIndex = -1;
        ImGui.Text("vgmstream: " + (File.Exists(decoderPath) ? Path.GetFileName(decoderPath) : "not set"));
        ImGui.SameLine();
        if (ImGui.Button("Choose vgmstream…")) {
            PlatformUtils.ShowFileDialog(files => {
                if (files.Length == 0) return;
                EditorWindow.CurrentWindow?.InvokeFromUIThread(() => {
                    decoderPath = files[0];
                    AppConfig.Instance.VgmstreamCliPath.Set(decoderPath);
                    StartBankFormatDetection(restart: true);
                });
            }, decoderPath, [new FileFilter("vgmstream-cli.exe", "exe"), new FileFilter("All files", "*")]);
        }
        if (!File.Exists(decoderPath) && ImGui.IsItemHovered()) {
            ImGui.SetNextWindowSizeConstraints(new System.Numerics.Vector2(220 * UI.UIScale, 0), new System.Numerics.Vector2(320 * UI.UIScale, float.MaxValue));
            ImGui.BeginTooltip();
            ImGui.TextWrapped("Choose vgmstream-cli.exe to play audio and detect Format.");
            ImGui.EndTooltip();
        }

        var visibleIndices = Enumerable.Range(0, container.Entries.Count).Where(i => MatchesFilter(container.Entries[i])).ToArray();
        if (ImGui.Button($"Select all ({container.Entries.Count})")) {
            foreach (var index in Enumerable.Range(0, container.Entries.Count)) selectedEntryIndices.Add(index);
        }
        ImGui.SameLine();
        ImGui.BeginDisabled(selectedEntryIndices.Count == 0);
        if (ImGui.Button($"Clear selection ({selectedEntryIndices.Count})")) selectedEntryIndices.Clear();
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Play selected")) PlaySelected();
        ImGui.SameLine();
        if (ImGui.Button("Stop")) StopPreview();
        ImGui.SameLine();
        ImGui.BeginDisabled(selectedEntryIndices.Count == 0);
        if (ImGui.Button($"Extract selected ({selectedEntryIndices.Count})")) ChooseExportFolder(false);
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Extract all")) ChooseExportFolder(true);
        ImGui.SameLine();
        if (durationScanBusy) {
            if (ImGui.Button("Cancel duration scan")) CancelDurationScan();
        } else if (ImGui.Button($"Scan durations ({visibleIndices.Length})")) {
            StartDurationScan(visibleIndices);
        }
        if (durationScanBusy) ImGui.Text($"Reading durations: {durationScanCompleted}/{durationScanTotal}");
        ImGui.TextWrapped(GetStatus());

        if (!ImGui.BeginTable("WwiseMediaEntries", 4, ImGuiTableFlags.Resizable | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.Sortable)) return;
        ImGui.TableSetupColumn("Extract", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort | ImGuiTableColumnFlags.NoResize, 52 * UI.UIScale);
        ImGui.TableSetupColumn("Audio Source", ImGuiTableColumnFlags.WidthFixed, 300 * UI.UIScale);
        ImGui.TableSetupColumn("Duration", ImGuiTableColumnFlags.WidthFixed, 88 * UI.UIScale);
        ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, 125 * UI.UIScale);
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableHeadersRow();

        var sortSpecs = ImGui.TableGetSortSpecs().Specs;
        IEnumerable<int> rowIndices = visibleIndices;
        if (sortSpecs.ColumnIndex == 1) {
            rowIndices = sortSpecs.SortDirection == ImGuiSortDirection.Ascending
                ? visibleIndices.OrderBy(i => GetEntryDisplayName(container.Entries[i]), StringComparer.OrdinalIgnoreCase)
                : visibleIndices.OrderByDescending(i => GetEntryDisplayName(container.Entries[i]), StringComparer.OrdinalIgnoreCase);
        } else if (sortSpecs.ColumnIndex == 2) {
            Dictionary<int, double?> knownDurations;
            HashSet<int> scanned;
            lock (stateLock) {
                knownDurations = new Dictionary<int, double?>(mediaDurations);
                scanned = new HashSet<int>(mediaDurationScanned);
            }
            var knownRows = visibleIndices.Where(i => scanned.Contains(i) && knownDurations.TryGetValue(i, out var duration) && duration.HasValue);
            knownRows = sortSpecs.SortDirection == ImGuiSortDirection.Ascending
                ? knownRows.OrderBy(i => knownDurations[i]!.Value)
                : knownRows.OrderByDescending(i => knownDurations[i]!.Value);
            var knownSet = knownRows.ToHashSet();
            rowIndices = knownRows.Concat(visibleIndices.Where(i => !knownSet.Contains(i)));
        } else if (sortSpecs.ColumnIndex == 3) {
            rowIndices = sortSpecs.SortDirection == ImGuiSortDirection.Ascending
                ? visibleIndices.OrderBy(i => GetEntryTypeName(container.Entries[i].Type), StringComparer.OrdinalIgnoreCase)
                : visibleIndices.OrderByDescending(i => GetEntryTypeName(container.Entries[i].Type), StringComparer.OrdinalIgnoreCase);
        }

        foreach (var i in rowIndices) {
            var entry = container.Entries[i];
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            var isChecked = selectedEntryIndices.Contains(i);
            if (ImGui.Checkbox($"##WwiseSelected{i}", ref isChecked)) {
                if (isChecked) selectedEntryIndices.Add(i);
                else selectedEntryIndices.Remove(i);
            }
            ImGui.TableNextColumn();
            var clickedSource = ImGui.Selectable($"{GetEntryDisplayName(entry)}##WwiseEntry{i}", selectedIndex == i, ImGuiSelectableFlags.SpanAllColumns);
            if (clickedSource) selectedIndex = i;
            if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) {
                selectedIndex = i;
                PlayEntry(i);
            }
            if (ImGui.BeginPopupContextItem($"##WwiseEntryContext{i}")) {
                if (ImGui.MenuItem("Source Editor", false, entry.Type != WwiseAudioEntryType.EmbeddedBank)) OpenSourceEditor(i);
                if (ImGui.MenuItem("Copy WEM ID", false, entry.Type != WwiseAudioEntryType.EmbeddedBank)) {
                    EditorWindow.CurrentWindow?.CopyToClipboard(entry.Id.ToString(), $"Copied WEM ID: {entry.Id}");
                }
                ImGui.EndPopup();
            }
            ImGui.TableNextColumn();
            string durationLabel;
            lock (stateLock) {
                durationLabel = mediaDurations.TryGetValue(i, out var duration) && duration.HasValue
                    ? FormatDuration(duration.Value)
                    : mediaDurationScanned.Contains(i) ? "—" : "…";
            }
            ImGui.TextUnformatted(durationLabel);
            ImGui.TableNextColumn();
            ImGui.Text(GetEntryTypeName(entry.Type));
        }
        ImGui.EndTable();
    }

    private static string GetSoundBankVersionLabel(uint version)
    {
        var wwiseYear = version switch {
            34 => "2008",
            44 => "2009",
            48 or 53 => "2010",
            62 or 65 => "2011",
            88 => "2013",
            113 => "2015",
            120 => "2016",
            125 => "2017",
            132 => "2018",
            134 or 135 => "2019",
            140 => "2021",
            145 => "2022",
            150 => "2023",
            _ => null,
        };
        return wwiseYear == null
            ? $"SoundBank version: {version}"
            : $"SoundBank version: {version} · Wwise: {wwiseYear}";
    }

    private bool MatchesFilter(WwiseAudioEntry entry)
    {
        return string.IsNullOrWhiteSpace(filter)
            || entry.Id.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase)
            || (WwiseNamesCatalog.GetName(namesPath, entry.Id)?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false)
            || GetEntryTypeName(entry.Type).Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private void DrawOpenWwiseFilesButton()
    {
        if (!ImGui.Button("Open Wwise file(s)…")) return;
        ChooseAndOpenWwiseFiles(
            [new FileFilter("Wwise audio", "bnk", "pck", "x64", "sbnk"), new FileFilter("All files", "*")],
            allowMultiple: true);
    }

    private string GetEntryDisplayName(WwiseAudioEntry entry)
    {
        var name = WwiseNamesCatalog.GetName(namesPath, entry.Id);
        return string.IsNullOrWhiteSpace(name) ? entry.Id.ToString() : name;
    }

    private void StartDurationScan(int[] indices)
    {
        if (!File.Exists(decoderPath)) {
            SetStatus("Set vgmstream-cli.exe before scanning durations.");
            return;
        }

        var candidates = indices.Distinct().Where(i => i >= 0 && i < container!.Entries.Count).ToArray();
        lock (stateLock) {
            if (durationScanBusy) return;
            foreach (var index in candidates.Where(i => container!.Entries[i].Type == WwiseAudioEntryType.EmbeddedBank)) {
                mediaDurations[index] = null;
                mediaDurationScanned.Add(index);
            }
            candidates = candidates.Where(i => !mediaDurationScanned.Contains(i)).ToArray();
            if (candidates.Length == 0) {
                status = "Durations are already scanned for the current filter.";
                return;
            }
            durationScanBusy = true;
            durationScanCompleted = 0;
            durationScanTotal = candidates.Length;
            durationScanCancellation = new CancellationTokenSource();
        }

        var cancellation = durationScanCancellation!;
        var tempDirectory = Path.Combine(Path.GetTempPath(), "REE-Content-Editor", "Wwise", "durations-" + Guid.NewGuid().ToString("N"));
        _ = Task.Run(async () => {
            try {
                Directory.CreateDirectory(tempDirectory);
                const int parallelScans = 3;
                for (var offset = 0; offset < candidates.Length; offset += parallelScans) {
                    cancellation.Token.ThrowIfCancellationRequested();
                    var batch = candidates.Skip(offset).Take(parallelScans);
                    await Task.WhenAll(batch.Select(async index => {
                        var entry = container!.Entries[index];
                        double? duration = null;
                        try {
                            duration = await ReadMediaDurationAsync(index, entry, tempDirectory, cancellation.Token);
                        } catch (OperationCanceledException) {
                            throw;
                        } catch (Exception e) {
                            Logger.Debug(e, $"Could not read duration for Wwise media {entry.Id}");
                        }
                        lock (stateLock) {
                            mediaDurations[index] = duration;
                            mediaDurationScanned.Add(index);
                            durationScanCompleted++;
                        }
                    }));
                }
                SetStatus("Duration scan complete.");
            } catch (OperationCanceledException) {
                SetStatus("Duration scan cancelled.");
            } catch (Exception e) {
                SetStatus("Duration scan failed: " + e.Message);
                Logger.Error(e, "Failed to scan Wwise media durations");
            } finally {
                lock (stateLock) {
                    durationScanBusy = false;
                    if (ReferenceEquals(durationScanCancellation, cancellation)) durationScanCancellation = null;
                }
                DeletePreviewFiles(tempDirectory);
                cancellation.Dispose();
            }
        });
    }

    private async Task<double?> ReadMediaDurationAsync(int index, WwiseAudioEntry entry, string tempDirectory, CancellationToken cancellationToken)
    {
        var wemPath = Path.Combine(tempDirectory, $"{index}-{entry.Id}.wem");
        try {
            CopyEntryTo(entry, wemPath);
            cancellationToken.ThrowIfCancellationRequested();
            var startInfo = new ProcessStartInfo {
                FileName = decoderPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(decoderPath) ?? AppContext.BaseDirectory,
            };
            startInfo.ArgumentList.Add("-m");
            startInfo.ArgumentList.Add(wemPath);
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start()) throw new InvalidOperationException("Could not start vgmstream-cli.exe.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using (cancellationToken.Register(() => {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            })) {
                await process.WaitForExitAsync(cancellationToken);
            }
            var output = await stdout + Environment.NewLine + await stderr;
            if (process.ExitCode != 0) return null;
            var match = WwiseDurationRegex.Match(output);
            if (!match.Success
                || !double.TryParse(match.Groups["minutes"].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minutes)
                || !double.TryParse(match.Groups["seconds"].Value, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var seconds)) return null;
            return minutes * 60 + seconds;
        } finally {
            try { File.Delete(wemPath); } catch { }
        }
    }

    private void CancelDurationScan()
    {
        CancellationTokenSource? cancellation;
        lock (stateLock) cancellation = durationScanCancellation;
        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private static string FormatDuration(double seconds)
    {
        return seconds.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);
    }

    private void StartBankFormatDetection(bool restart = false)
    {
        if (container == null) return;
        var entry = container.Entries.FirstOrDefault(item => item.Type != WwiseAudioEntryType.EmbeddedBank && item.Size > 0);
        if (entry == null) {
            lock (stateLock) detectedBankFormat = container.HasHircChunk ? "Open paired media bank/PCK" : "No WEM media";
            return;
        }
        if (!File.Exists(decoderPath)) {
            lock (stateLock) detectedBankFormat = "Choose vgmstream to detect";
            return;
        }

        int generation;
        string decoder = decoderPath;
        lock (stateLock) {
            if (formatScanStarted && !restart) return;
            formatScanStarted = true;
            generation = ++formatScanGeneration;
            detectedBankFormat = "Reading…";
        }

        _ = Task.Run(async () => {
            var tempDirectory = Path.Combine(Path.GetTempPath(), "REE-Content-Editor", "Wwise", "format-" + Guid.NewGuid().ToString("N"));
            try {
                Directory.CreateDirectory(tempDirectory);
                var wemPath = Path.Combine(tempDirectory, entry.Id + ".wem");
                CopyEntryTo(entry, wemPath);
                var startInfo = new ProcessStartInfo {
                    FileName = decoder,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(decoder) ?? AppContext.BaseDirectory,
                };
                startInfo.ArgumentList.Add("-m");
                startInfo.ArgumentList.Add(wemPath);
                using var process = new Process { StartInfo = startInfo };
                if (!process.Start()) throw new InvalidOperationException("Could not start vgmstream-cli.exe.");
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                await Task.WhenAll(stdoutTask, stderrTask);
                if (process.ExitCode != 0) throw new InvalidOperationException((await stderrTask).Trim());
                var output = await stdoutTask;
                var match = WwiseEncodingRegex.Match(output);
                if (!match.Success) throw new InvalidDataException("vgmstream did not report an audio format.");
                var format = NormalizeWwiseFormat(match.Groups["encoding"].Value);
                lock (stateLock) {
                    if (generation == formatScanGeneration) detectedBankFormat = format;
                }
            } catch (Exception e) {
                Logger.Debug(e, "Could not detect Wwise bank format");
                lock (stateLock) {
                    if (generation == formatScanGeneration) detectedBankFormat = "Format unavailable";
                }
            } finally {
                DeletePreviewFiles(tempDirectory);
            }
        });
    }

    private static string NormalizeWwiseFormat(string encoding)
    {
        if (encoding.Contains("Opus", StringComparison.OrdinalIgnoreCase)) return "WEM Opus";
        if (encoding.Contains("Vorbis", StringComparison.OrdinalIgnoreCase)) return "WEM Vorbis";
        if (encoding.Contains("XMA", StringComparison.OrdinalIgnoreCase)) return "WEM XMA";
        if (encoding.Contains("ADPCM", StringComparison.OrdinalIgnoreCase)) return "WEM ADPCM";
        if (encoding.Contains("AAC", StringComparison.OrdinalIgnoreCase)) return "WEM AAC";
        if (encoding.Contains("ATRAC", StringComparison.OrdinalIgnoreCase)) return "WEM ATRAC";
        if (encoding.Contains("PCM", StringComparison.OrdinalIgnoreCase)) return "PCM";
        return encoding.Trim();
    }

    private string GetBankFormat()
    {
        lock (stateLock) return detectedBankFormat;
    }

    private void OpenSourceEditor(int index)
    {
        if (container == null || index < 0 || index >= container.Entries.Count) return;
        var entry = container.Entries[index];
        if (entry.Type == WwiseAudioEntryType.EmbeddedBank) return;
        var canDecode = File.Exists(decoderPath);

        CancellationTokenSource? previous;
        CancellationTokenSource cancellation = new();
        int generation;
        lock (stateLock) {
            previous = sourceEditorCancellation;
            sourceEditorCancellation = cancellation;
            generation = ++sourceEditorGeneration;
            sourceEditorEntryIndex = index;
            sourceEditorOpen = true;
            sourceEditorWaveform = [];
            sourceEditorDuration = 0;
            sourceEditorSampleRate = 0;
            sourceEditorChannels = 0;
            sourceEditorFormat = "";
            sourceEditorStatus = canDecode ? "Decoding waveform…" : "Set path to vgmstream-cli.exe to build the waveform.";
        }
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }
        if (!canDecode) {
            lock (stateLock) {
                if (ReferenceEquals(sourceEditorCancellation, cancellation)) sourceEditorCancellation = null;
            }
            cancellation.Dispose();
            return;
        }

        var decoder = decoderPath;
        _ = Task.Run(async () => {
            var tempDirectory = Path.Combine(Path.GetTempPath(), "REE-Content-Editor", "Wwise", "source-" + Guid.NewGuid().ToString("N"));
            try {
                Directory.CreateDirectory(tempDirectory);
                var wemPath = Path.Combine(tempDirectory, entry.Id + ".wem");
                var wavPath = Path.Combine(tempDirectory, entry.Id + ".wav");
                CopyEntryTo(entry, wemPath);
                cancellation.Token.ThrowIfCancellationRequested();
                var startInfo = new ProcessStartInfo {
                    FileName = decoder,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(decoder) ?? AppContext.BaseDirectory,
                };
                startInfo.ArgumentList.Add("-D");
                startInfo.ArgumentList.Add("2");
                startInfo.ArgumentList.Add("-o");
                startInfo.ArgumentList.Add(wavPath);
                startInfo.ArgumentList.Add(wemPath);
                using var process = new Process { StartInfo = startInfo };
                if (!process.Start()) throw new InvalidOperationException("Could not start vgmstream-cli.exe.");
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();
                using var registration = cancellation.Token.Register(() => {
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                });
                await process.WaitForExitAsync(cancellation.Token);
                await Task.WhenAll(stdoutTask, stderrTask);
                if (process.ExitCode != 0) throw new InvalidOperationException((await stderrTask).Trim());
                var waveform = ReadPcmWaveform(wavPath);
                lock (stateLock) {
                    if (generation != sourceEditorGeneration) return;
                    sourceEditorWaveform = waveform.Peaks;
                    sourceEditorDuration = waveform.Duration;
                    sourceEditorSampleRate = waveform.SampleRate;
                    sourceEditorChannels = waveform.Channels;
                    sourceEditorFormat = GetBankFormat();
                    sourceEditorStatus = "";
                }
            } catch (OperationCanceledException) {
                // A new source was selected or the editor was closed.
            } catch (Exception e) {
                lock (stateLock) {
                    if (generation == sourceEditorGeneration) sourceEditorStatus = "Could not build waveform: " + e.Message;
                }
            } finally {
                DeletePreviewFiles(tempDirectory);
                lock (stateLock) {
                    if (ReferenceEquals(sourceEditorCancellation, cancellation)) sourceEditorCancellation = null;
                }
                cancellation.Dispose();
            }
        });
    }

    private void DrawSourceEditorWindow()
    {
        if (!sourceEditorOpen || container == null || sourceEditorEntryIndex < 0 || sourceEditorEntryIndex >= container.Entries.Count) return;
        var entry = container.Entries[sourceEditorEntryIndex];
        ImGui.SetNextWindowSize(new System.Numerics.Vector2(760 * UI.UIScale, 410 * UI.UIScale), ImGuiCond.FirstUseEver);
        var windowTitle = $"{GetEntryDisplayName(entry)} · Source Editor##WwiseSourceEditor{GetHashCode()}";
        if (ImGui.Begin(windowTitle, ref sourceEditorOpen)) {
            if (ImGui.SmallButton("Play")) PlayEntry(sourceEditorEntryIndex);
            ImGui.SameLine();
            if (ImGui.SmallButton("Stop")) StopPreview();
            ImGui.SameLine();
            ImGui.TextColored(Colors.Faded, $"{GetEntryDisplayName(entry)} · WEM ID {entry.Id}");
            ImGui.TextWrapped(Handle.Filepath);
            string sourceStatus;
            float[] peaks;
            double duration;
            int sampleRate;
            int channels;
            string format;
            lock (stateLock) {
                sourceStatus = sourceEditorStatus;
                peaks = sourceEditorWaveform;
                duration = sourceEditorDuration;
                sampleRate = sourceEditorSampleRate;
                channels = sourceEditorChannels;
                format = sourceEditorFormat;
            }
            if (!string.IsNullOrEmpty(sourceStatus)) ImGui.TextWrapped(sourceStatus);
            if (peaks.Length > 0) {
                ImGui.Text($"Peak waveform · {FormatDuration(duration)} s · {sampleRate} Hz · {channels} ch");
                DrawSourceWaveform(peaks, duration);
                ImGui.Text($"Timeline: 0.000–{FormatDuration(duration)} s");
            }
            if (string.IsNullOrWhiteSpace(format) || format is "Reading…" or "Format unavailable") format = GetBankFormat();
            ImGui.Text("Format: " + format);
        }
        ImGui.End();
        if (!sourceEditorOpen) CancelSourceEditorDecode();
    }

    private static void DrawSourceWaveform(float[] peaks, double duration)
    {
        var available = ImGui.GetContentRegionAvail();
        // Keep the waveform inside the Source Editor's current content width so it
        // follows both wider and narrower window sizes instead of being clipped.
        var width = Math.Max(1f, available.X);
        var height = 136 * UI.UIScale;
        var origin = ImGui.GetCursorScreenPos();
        var size = new System.Numerics.Vector2(width, height);
        var drawList = ImGui.GetWindowDrawList();
        var right = origin.X + size.X;
        var centerY = origin.Y + size.Y * 0.5f;
        drawList.AddRectFilled(origin, origin + size, 0xff2d2d2d);
        for (var grid = 0; grid <= 8; grid++) {
            var x = origin.X + size.X * grid / 8;
            drawList.AddLine(new System.Numerics.Vector2(x, origin.Y), new System.Numerics.Vector2(x, origin.Y + size.Y), 0xff454545);
            var time = duration * grid / 8;
            drawList.AddText(new System.Numerics.Vector2(x + 3, origin.Y + 3), 0xffbdbdbd, time.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
        }
        drawList.AddLine(new System.Numerics.Vector2(origin.X, centerY), new System.Numerics.Vector2(right, centerY), 0xff8a8a8a);
        var barWidth = Math.Max(1f, size.X / peaks.Length);
        for (var i = 0; i < peaks.Length; i++) {
            var amplitude = Math.Clamp(peaks[i], 0f, 1f) * size.Y * 0.48f;
            if (amplitude < 1) continue;
            var left = origin.X + i * barWidth;
            drawList.AddRectFilled(
                new System.Numerics.Vector2(left, centerY - amplitude),
                new System.Numerics.Vector2(Math.Min(left + barWidth, right), centerY + amplitude),
                0xffb4b4b4);
        }
        ImGui.Dummy(size);
    }

    private static WwiseWaveform ReadPcmWaveform(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        if (new string(reader.ReadChars(4)) != "RIFF") throw new InvalidDataException("vgmstream output is not a WAV file.");
        var riffSize = reader.ReadUInt32();
        if (new string(reader.ReadChars(4)) != "WAVE") throw new InvalidDataException("vgmstream output has no WAVE header.");
        var scanEnd = Math.Min(stream.Length, 8L + riffSize);
        ushort formatTag = 0;
        ushort channels = 0;
        ushort bitsPerSample = 0;
        ushort blockAlign = 0;
        int sampleRate = 0;
        long dataStart = -1;
        uint dataSize = 0;
        while (stream.Position + 8 <= scanEnd) {
            var chunk = new string(reader.ReadChars(4));
            var chunkSize = reader.ReadUInt32();
            var chunkStart = stream.Position;
            if (chunkSize > scanEnd - chunkStart) throw new InvalidDataException("A WAV chunk extends beyond the file.");
            if (chunk == "fmt " && chunkSize >= 16) {
                formatTag = reader.ReadUInt16();
                channels = reader.ReadUInt16();
                sampleRate = checked((int)reader.ReadUInt32());
                _ = reader.ReadUInt32();
                blockAlign = reader.ReadUInt16();
                bitsPerSample = reader.ReadUInt16();
            } else if (chunk == "data") {
                dataStart = chunkStart;
                dataSize = chunkSize;
            }
            stream.Position = chunkStart + chunkSize + (chunkSize & 1);
        }
        if (formatTag != 1 || bitsPerSample != 16 || channels == 0 || blockAlign == 0 || sampleRate <= 0 || dataStart < 0) {
            throw new InvalidDataException("The decoded WAV is not 16-bit PCM.");
        }
        var frames = dataSize / blockAlign;
        if (frames == 0) throw new InvalidDataException("The decoded WAV contains no samples.");
        var bucketCount = (int)Math.Min(1400, Math.Max(300, frames));
        var peaks = new float[bucketCount];
        stream.Position = dataStart;
        for (long frame = 0; frame < frames; frame++) {
            var bucket = (int)(frame * bucketCount / frames);
            for (var channel = 0; channel < channels; channel++) {
                var amplitude = Math.Abs((int)reader.ReadInt16()) / 32768f;
                peaks[bucket] = Math.Max(peaks[bucket], amplitude);
            }
        }
        return new WwiseWaveform(peaks, sampleRate, channels, (double)frames / sampleRate);
    }

    private static void ApplyPreviewVolume(string path, float volumePercent)
    {
        var gain = Math.Clamp(volumePercent, 0f, 100f) / 100f;
        if (gain >= 0.9999f) return;

        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var reader = new BinaryReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        if (new string(reader.ReadChars(4)) != "RIFF") throw new InvalidDataException("Decoded preview is not a RIFF WAV file.");
        var riffSize = reader.ReadUInt32();
        if (new string(reader.ReadChars(4)) != "WAVE") throw new InvalidDataException("Decoded preview has no WAVE header.");
        var scanEnd = Math.Min(stream.Length, 8L + riffSize);
        ushort formatTag = 0;
        ushort bitsPerSample = 0;
        long dataStart = -1;
        uint dataSize = 0;
        while (stream.Position + 8 <= scanEnd) {
            var chunk = new string(reader.ReadChars(4));
            var chunkSize = reader.ReadUInt32();
            var chunkStart = stream.Position;
            if (chunkSize > scanEnd - chunkStart) throw new InvalidDataException("A decoded WAV chunk extends beyond the file.");
            if (chunk == "fmt " && chunkSize >= 16) {
                formatTag = reader.ReadUInt16();
                _ = reader.ReadUInt16();
                _ = reader.ReadUInt32();
                _ = reader.ReadUInt32();
                _ = reader.ReadUInt16();
                bitsPerSample = reader.ReadUInt16();
            } else if (chunk == "data") {
                dataStart = chunkStart;
                dataSize = chunkSize;
            }
            stream.Position = chunkStart + chunkSize + (chunkSize & 1);
        }
        if (formatTag != 1 || bitsPerSample != 16 || dataStart < 0) {
            throw new InvalidDataException("Preview volume adjustment requires 16-bit PCM WAV data.");
        }

        stream.Position = dataStart;
        var buffer = new byte[64 * 1024];
        long processed = 0;
        while (processed + 1 < dataSize) {
            var bytesToRead = (int)Math.Min(buffer.Length, (dataSize - processed) & ~1L);
            var read = stream.Read(buffer, 0, bytesToRead);
            if (read < 2) throw new EndOfStreamException("Decoded WAV audio data is truncated.");
            read &= ~1;
            for (var i = 0; i < read; i += 2) {
                var sample = unchecked((short)(buffer[i] | (buffer[i + 1] << 8)));
                var scaled = Math.Clamp((int)Math.Round(sample * gain), short.MinValue, short.MaxValue);
                buffer[i] = (byte)scaled;
                buffer[i + 1] = (byte)(scaled >> 8);
            }
            stream.Position = dataStart + processed;
            stream.Write(buffer, 0, read);
            processed += read;
            stream.Position = dataStart + processed;
        }
    }

    private sealed record WwiseWaveform(float[] Peaks, int SampleRate, int Channels, double Duration);

    private void CancelSourceEditorDecode()
    {
        CancellationTokenSource? cancellation;
        lock (stateLock) {
            sourceEditorGeneration++;
            cancellation = sourceEditorCancellation;
            sourceEditorCancellation = null;
        }
        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void DrawEventBrowser()
    {
        var events = container!.HircObjects.Where(o => o.TypeCode == 4).ToArray();
        ImGui.SetNextItemOpen(false, ImGuiCond.FirstUseEver);
        if (!ImGui.TreeNode($"Event Browser ({events.Length})##WwiseEventBrowserCompact")) return;

        ImGui.SetNextItemWidth(Math.Min(360 * UI.UIScale, ImGui.GetContentRegionAvail().X));
        if (ImGui.InputTextWithHint("##WwiseEventFilter", "Search Event ID or name", ref eventFilter, 128)) {
            selectedEventId = null;
        }
        ImGui.SameLine();
        if (isBgmBank) {
            ImGui.TextColored(Colors.Warning, "BGM preview needs the game's State/RTPC values");
        } else {
            ImGui.TextColored(File.Exists(wwiserPath) ? Colors.TextActive : Colors.Faded,
                File.Exists(wwiserPath) ? "Event preview ready" : "WWiser optional · preview unavailable");
        }
        DrawWwiseOptionalTools();

        var visibleEvents = events.Where(item => string.IsNullOrWhiteSpace(eventFilter)
            || item.Id.ToString().Contains(eventFilter, StringComparison.OrdinalIgnoreCase)
            || (WwiseNamesCatalog.GetName(namesPath, item.Id)?.Contains(eventFilter, StringComparison.OrdinalIgnoreCase) ?? false)).ToArray();
        var tableHeight = Math.Min(520 * UI.UIScale, Math.Max(240 * UI.UIScale, ImGui.GetContentRegionAvail().Y * 0.65f));
        if (ImGui.BeginTable("WwiseEventBrowser", 1, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersInnerV, new System.Numerics.Vector2(0, tableHeight))) {
            ImGui.TableSetupColumn(isBgmBank ? "Event · game State dependent" : "Event · double-click to play", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableHeadersRow();
            foreach (var item in visibleEvents) {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                var clicked = ImGui.Selectable(GetEventDisplayName(item.Id) + $"##WwiseEvent{item.Id}", selectedEventId == item.Id);
                if (clicked) selectedEventId = item.Id;
                if (!isBgmBank && ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) {
                    selectedEventId = item.Id;
                    PlayEventById(item.Id);
                }
            }
            ImGui.EndTable();
        }

        if (!string.IsNullOrWhiteSpace(eventFilter) && visibleEvents.Length == 0) {
            ImGui.TextColored(Colors.Warning, $"No Event matching ‘{eventFilter}’ was found in this bank.");
        }

        var selectedEvent = selectedEventId is uint selectedId ? events.FirstOrDefault(item => item.Id == selectedId) : null;
        if (autoPlaySelectedEvent) {
            autoPlaySelectedEvent = false;
            if (selectedEvent != null) PlayEventById(selectedEvent.Id);
        }
        if (selectedEvent != null) {
            bool previewBusy;
            bool hasPreview;
            string[] previewVariants;
            string[] previewSourceIds;
            lock (stateLock) {
                previewBusy = eventPreviewBusy;
                hasPreview = eventPreviewForId == selectedEvent.Id && eventPreviewVariants.Length > 0;
                previewVariants = hasPreview ? eventPreviewVariants : [];
                previewSourceIds = hasPreview ? eventPreviewVariantSourceIds : [];
            }
            if (hasPreview) {
                selectedEventPreviewVariant = Math.Clamp(selectedEventPreviewVariant, 0, previewVariants.Length - 1);
                var selectedSourceId = selectedEventPreviewVariant < previewSourceIds.Length
                    ? previewSourceIds[selectedEventPreviewVariant]
                    : "";
                var selectedPreviewName = string.IsNullOrWhiteSpace(selectedSourceId)
                    ? $"Preview {selectedEventPreviewVariant + 1}"
                    : $"SourceID {selectedSourceId}";
                var variantLabel = previewVariants.Length == 1
                    ? selectedPreviewName
                    : $"{selectedPreviewName} ({selectedEventPreviewVariant + 1}/{previewVariants.Length})";
                ImGui.SetNextItemWidth(Math.Min(380 * UI.UIScale, ImGui.GetContentRegionAvail().X));
                if (previewVariants.Length > 1 && ImGui.BeginCombo("##WwiseEventVariant", variantLabel)) {
                    for (var i = 0; i < previewVariants.Length; i++) {
                        var sourceId = i < previewSourceIds.Length ? previewSourceIds[i] : "";
                        var label = string.IsNullOrWhiteSpace(sourceId)
                            ? $"Preview {i + 1}"
                            : $"SourceID {sourceId}";
                        if (ImGui.Selectable($"{label}##WwiseEventVariant{i}", selectedEventPreviewVariant == i)) selectedEventPreviewVariant = i;
                    }
                    ImGui.EndCombo();
                } else if (previewVariants.Length == 1) {
                    ImGui.TextUnformatted(variantLabel);
                }
                ImGui.SameLine();
            }
            ImGui.BeginDisabled(previewBusy || isBgmBank);
                if (ImGui.SmallButton(isBgmBank ? "Event preview unavailable" : previewBusy ? "Preparing Event…" : "Play Event")) {
                if (hasPreview) PlaySelectedEventPreview(selectedEvent.Id, selectedEventPreviewVariant, previewVariants);
                else PlayEventById(selectedEvent.Id);
            }
            ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.SmallButton("Copy Event ID")) {
                EditorWindow.CurrentWindow?.CopyToClipboard(selectedEvent.Id.ToString(), $"Copied Event ID: {selectedEvent.Id}");
            }
            if (isBgmBank) {
                ImGui.TextColored(Colors.Faded, container.Entries.Any(entry => entry.Type != WwiseAudioEntryType.EmbeddedBank)
                    ? "Play an Audio Source below to hear the file without game State logic."
                    : "Open the paired media bank or PCK to play individual Audio Sources.");
            }
        }

        ImGui.TreePop();
    }

    private void DrawWwiseOptionalTools()
    {
        ImGui.SetNextItemOpen(false, ImGuiCond.FirstUseEver);
        if (!ImGui.TreeNode("Optional names and preview tools")) return;

        ImGui.Text("WWiser");
        ImGui.SameLine();
        ImGui.TextColored(File.Exists(wwiserPath) ? Colors.TextActive : Colors.Faded,
            File.Exists(wwiserPath) ? Path.GetFileName(wwiserPath) : "not installed / not selected");
        ImGui.SameLine();
        if (ImGui.SmallButton("Choose WWiser…")) {
            PlatformUtils.ShowFileDialog(files => {
                if (files.Length == 0) return;
                EditorWindow.CurrentWindow?.InvokeFromUIThread(() => {
                    wwiserPath = files[0];
                    AppConfig.Instance.WwiserPath.Set(wwiserPath);
                });
            }, wwiserPath, [new FileFilter("WWiser", "pyz", "py"), new FileFilter("All files", "*")]);
        }

        ImGui.Text("Game names");
        ImGui.SameLine();
        var nameCount = WwiseNamesCatalog.GetNameCount(namesPath);
        var hasNamesPath = !string.IsNullOrWhiteSpace(namesPath);
        var namesFileExists = hasNamesPath && File.Exists(namesPath);
        var namesFileLabel = GetWwiseNamesPathLabel(namesPath);
        var namesStatus = !hasNamesPath ? "wwnames.txt not set"
            : !namesFileExists ? $"File not found · {namesFileLabel}"
            : nameCount > 0 ? $"{nameCount} names · {namesFileLabel}"
            : $"{namesFileLabel} · no names found";
        ImGui.TextColored(namesFileExists && nameCount > 0 ? Colors.TextActive : Colors.Faded, namesStatus);
        ImGui.SameLine();
        if (ImGui.SmallButton("Choose Wwise names file…")) {
            var window = EditorWindow.CurrentWindow;
            PlatformUtils.ShowFileDialog(files => {
                if (files.Length == 0) return;
                window?.InvokeFromUIThread(() => {
                    namesPath = files[0];
                    AppConfig.Instance.SetGameWwiseNamesPath(workspace.Env.Config.Game, namesPath);
                    ReloadWwiseNames();
                });
            }, namesPath, [new FileFilter("wwnames.txt", "txt"), new FileFilter("All files", "*")]);
        }
        if (namesFileExists) {
            ImGui.SameLine();
            if (ImGui.SmallButton("Reload names")) ReloadWwiseNames();
        }
        ImGui.TextColored(Colors.Faded, "WWiser is optional. Without it, banks still open, extract, and play individual media.");
        ImGui.TreePop();
    }

    private void ReloadWwiseNames()
    {
        try {
            var count = WwiseNamesCatalog.Reload(namesPath);
            SetStatus(count > 0
                ? $"Loaded {count} names from {GetWwiseNamesPathLabel(namesPath)}."
                : $"Selected {GetWwiseNamesPathLabel(namesPath)}, but found no readable names.");
        } catch (Exception e) {
            SetStatus("Could not read wwnames.txt: " + e.Message);
            Logger.Error(e, "Could not load Wwise names file");
        }
    }

    private string GetEventDisplayName(uint id)
    {
        var name = WwiseNamesCatalog.GetName(namesPath, id);
        return string.IsNullOrWhiteSpace(name) ? id.ToString() : name;
    }

    private static string GetWwiseNamesPathLabel(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "wwnames.txt";
        var directory = Path.GetFileName(Path.GetDirectoryName(path));
        var fileName = Path.GetFileName(path);
        return string.IsNullOrWhiteSpace(directory) ? fileName : Path.Combine(directory, fileName);
    }

    private void PlayEventById(uint eventId)
    {
        if (isBgmBank) {
            SetStatus("BGM Event playback requires the game's State/RTPC values. Play an individual Audio Source instead.");
            return;
        }
        string[] variants;
        lock (stateLock) variants = eventPreviewForId == eventId ? eventPreviewVariants : [];
        if (variants.Length > 0) {
            selectedEventPreviewVariant = Math.Clamp(selectedEventPreviewVariant, 0, variants.Length - 1);
            PlaySelectedEventPreview(eventId, selectedEventPreviewVariant, variants);
        } else {
            PrepareEventPreview(eventId, autoPlayWhenReady: true);
        }
    }

    internal void SetAnimationCompanionMedia(FileHandle? mediaBank, FileHandle? mediaPackage)
    {
        companionMediaBankHandle = mediaBank;
        companionMediaPackageHandle = mediaPackage;
    }

    internal async Task<string[]> PrepareEventAudioForAnimationAsync(uint eventId, string outputDirectory, CancellationToken cancellationToken)
    {
        if (!File.Exists(wwiserPath)) throw new InvalidOperationException("Event playback needs optional WWiser. Choose wwiser.pyz under Optional names and preview tools.");
        if (!File.Exists(decoderPath)) throw new InvalidOperationException("vgmstream-cli.exe was not found. Choose it before previewing an Event.");
        if (!File.Exists(FindDefaultPythonPath())) throw new InvalidOperationException("Python was not found. Install Python or add python.exe to PATH.");
        string[] recipes;
        TaskCompletionSource<string[]>? completion = null;
        lock (stateLock) {
            if (eventPreviewForId == eventId && eventPreviewVariants.Length > 0) {
                recipes = eventPreviewVariants;
            } else {
                recipes = [];
                completion = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                eventPreviewBuildCompletion = completion;
            }
        }

        if (completion != null) {
            PrepareEventPreview(eventId, logErrors: false);
            recipes = await completion.Task.WaitAsync(cancellationToken);
        }
        if (recipes.Length == 0 || recipes.Any(path => !File.Exists(path))) throw new InvalidOperationException($"No playable preview was built for every variant of Event {eventId}.");

        Directory.CreateDirectory(outputDirectory);
        var wavPaths = new string[recipes.Length];
        for (var index = 0; index < recipes.Length; index++) {
            cancellationToken.ThrowIfCancellationRequested();
            var wavPath = Path.Combine(outputDirectory, $"{eventId}-variant-{index + 1}.wav");
            if (!File.Exists(wavPath)) {
                try {
                    var startInfo = new ProcessStartInfo {
                        FileName = decoderPath,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        WorkingDirectory = Path.GetDirectoryName(decoderPath) ?? AppContext.BaseDirectory,
                    };
                    startInfo.ArgumentList.Add("-D");
                    startInfo.ArgumentList.Add("2");
                    startInfo.ArgumentList.Add("-o");
                    startInfo.ArgumentList.Add(wavPath);
                    startInfo.ArgumentList.Add(recipes[index]);
                    using var process = new Process { StartInfo = startInfo };
                    if (!process.Start()) throw new InvalidOperationException("Could not start vgmstream-cli.exe.");
                    var stdoutTask = process.StandardOutput.ReadToEndAsync();
                    var stderrTask = process.StandardError.ReadToEndAsync();
                    using (cancellationToken.Register(() => {
                        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                    })) {
                        await process.WaitForExitAsync(cancellationToken);
                    }
                    await Task.WhenAll(stdoutTask, stderrTask);
                    if (process.ExitCode != 0) {
                        var error = (await stderrTask).Trim();
                        throw new InvalidOperationException(string.IsNullOrEmpty(error) ? $"vgmstream could not decode Event {eventId}, variant {index + 1}." : error);
                    }
                } catch {
                    try { File.Delete(wavPath); } catch { }
                    throw;
                }
            }
            wavPaths[index] = wavPath;
        }
        return wavPaths;
    }

    private void ShowCompanionBankButtons(bool isMediaOnlyBank)
    {
        var companionBankPath = FindCompanionBankPath(isMediaOnlyBank);
        if (companionBankPath != null) {
            if (ImGui.Button(isMediaOnlyBank ? "Open matching logic bank" : "Open matching media bank")) {
                if (!isMediaOnlyBank) companionMediaBankPath = companionBankPath;
                EditorWindow.CurrentWindow?.OpenFiles([companionBankPath]);
            }
            ImGui.SameLine();
        }

        if (ImGui.Button(isMediaOnlyBank ? "Choose logic bank…" : "Choose media bank…")) {
            ChooseAndOpenWwiseFiles(
                [new FileFilter("Wwise banks", "bnk", "x64", "sbnk"), new FileFilter("All files", "*")],
                allowMultiple: false,
                onFilesChosen: isMediaOnlyBank ? null : files => companionMediaBankPath = files[0]);
        }

        if (isMediaOnlyBank) return;
        ImGui.SameLine();
        if (Handle.HandleType == FileHandleType.Disk && Path.IsPathFullyQualified(Handle.Filepath)) {
            var pckPath = Path.ChangeExtension(Handle.Filepath, ".pck");
            if (File.Exists(pckPath)) {
                if (ImGui.Button("Open matching PCK")) EditorWindow.CurrentWindow?.OpenFiles([pckPath]);
                ImGui.SameLine();
            }
        }
        if (ImGui.Button("Choose PCK…")) {
            ChooseAndOpenWwiseFiles([new FileFilter("Wwise PCK", "pck"), new FileFilter("All files", "*")], allowMultiple: true);
        }
    }

    private string? FindCompanionBankPath(bool isMediaOnlyBank)
    {
        if (Handle.HandleType != FileHandleType.Disk || !Path.IsPathFullyQualified(Handle.Filepath)) return null;
        var directory = Path.GetDirectoryName(Handle.Filepath);
        if (directory == null) return null;
        var stem = Path.GetFileNameWithoutExtension(Handle.Filepath);
        var marker = stem.IndexOf("_media", StringComparison.OrdinalIgnoreCase);
        var pairedStem = isMediaOnlyBank
            ? marker >= 0 ? stem.Remove(marker, "_media".Length) : stem
            : marker >= 0 ? stem : stem + "_media";
        if (string.Equals(stem, pairedStem, StringComparison.OrdinalIgnoreCase)) return null;

        var extensions = new[] { Path.GetExtension(Handle.Filepath), ".bnk", ".x64" };
        return extensions.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(extension => Path.Combine(directory, pairedStem + extension))
            .FirstOrDefault(File.Exists);
    }

    private void ChooseAndOpenWwiseFiles(FileFilter[] filters, bool allowMultiple, Action<string[]>? onFilesChosen = null)
    {
        var window = EditorWindow.CurrentWindow;
        if (window == null) return;

        PlatformUtils.ShowFileDialog(files => {
            if (files.Length == 0) return;
            window.InvokeFromUIThread(() => {
                onFilesChosen?.Invoke(files);
                window.OpenFiles(files);
            });
        }, Handle.HandleType == FileHandleType.Disk ? Handle.Filepath : null, filters, allowMultiple);
    }

    private string GetEntryTypeName(WwiseAudioEntryType type) => type switch {
        WwiseAudioEntryType.BankMedia when container?.HasMediaIndex == true && !container.HasHircChunk => "Media bank",
        WwiseAudioEntryType.BankMedia => "Prefetch",
        WwiseAudioEntryType.StreamedMedia => "Streamed",
        WwiseAudioEntryType.ExternalMedia => "External",
        WwiseAudioEntryType.EmbeddedBank => "Embedded BNK",
        _ => type.ToString(),
    };

    private static string FindDefaultDecoderPath()
    {
        var appDirectory = AppContext.BaseDirectory;
        var candidates = new[] {
            Path.Combine(appDirectory, "vgmstream-cli.exe"),
            Path.GetFullPath(Path.Combine(appDirectory, "..", "VGMstream", "vgmstream-cli.exe")),
        };
        return candidates.FirstOrDefault(File.Exists) ?? "";
    }

    private static string FindDefaultWwiserPath()
    {
        var appDirectory = AppContext.BaseDirectory;
        var candidates = new[] {
            Path.Combine(appDirectory, "wwiser.pyz"),
            Path.GetFullPath(Path.Combine(appDirectory, "..", "Wwiser", "wwiser.pyz")),
            @"C:\Games\MODDING\Wwiser\wwiser.pyz",
        };
        return candidates.FirstOrDefault(File.Exists) ?? "";
    }

    private static string FindDefaultPythonPath()
    {
        var fromPath = Environment.GetEnvironmentVariable("PATH")?
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory.Trim('"'), "python.exe"))
            .FirstOrDefault(File.Exists);
        if (!string.IsNullOrEmpty(fromPath)) return fromPath;

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var pythonRoot = Path.Combine(localAppData, "Programs", "Python");
        if (!Directory.Exists(pythonRoot)) return "";
        return Directory.EnumerateDirectories(pythonRoot, "Python*")
            .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase)
            .Select(path => Path.Combine(path, "python.exe"))
            .FirstOrDefault(File.Exists) ?? "";
    }

    private WwiseAudioEntry? GetSelectedEntry()
    {
        return container != null && selectedIndex >= 0 && selectedIndex < container.Entries.Count
            ? container.Entries[selectedIndex]
            : null;
    }

    private void ChooseExportFolder(bool all)
    {
        var selected = all
            ? container!.Entries.ToArray()
            : selectedEntryIndices.Order().Select(i => container!.Entries[i]).ToArray();
        if (!all && selected.Length == 0) {
            SetStatus("Check one or more rows to extract.");
            return;
        }
        PlatformUtils.ShowFolderDialog(folder => {
            if (string.IsNullOrWhiteSpace(folder)) return;
            _ = Task.Run(() => ExportEntries(folder, selected));
        });
    }

    private void ExportEntries(string folder, IReadOnlyList<WwiseAudioEntry> entries)
    {
        try {
            Directory.CreateDirectory(folder);
            var splitLanguages = entries.Select(e => e.Language).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();
            foreach (var entry in entries) {
                var outputFolder = splitLanguages && !string.IsNullOrWhiteSpace(entry.Language)
                    ? Path.Combine(folder, SanitizePathPart(entry.Language))
                    : folder;
                Directory.CreateDirectory(outputFolder);
                var extension = entry.Type == WwiseAudioEntryType.EmbeddedBank ? ".bnk" : ".wem";
                var outputPath = GetAvailablePath(Path.Combine(outputFolder, entry.Id + extension));
                try {
                    CopyEntryTo(entry, outputPath);
                } catch {
                    try { File.Delete(outputPath); } catch { }
                    throw;
                }
            }
            SetStatus($"Extracted {entries.Count} item(s) to {folder}");
        } catch (Exception e) {
            SetStatus("Extraction failed: " + e.Message);
            Logger.Error(e, "Failed to extract Wwise media");
        }
    }

    private static string GetAvailablePath(string path)
    {
        if (!File.Exists(path)) return path;
        var directory = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var i = 2; ; i++) {
            var candidate = Path.Combine(directory, $"{name} ({i}){extension}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private static string SanitizePathPart(string value)
    {
        foreach (var invalid in Path.GetInvalidFileNameChars()) value = value.Replace(invalid, '_');
        return string.IsNullOrWhiteSpace(value) ? "Unknown" : value;
    }

    private void CopyEntryTo(WwiseAudioEntry entry, string path)
    {
        lock (streamLock) {
            var source = Handle.Stream;
            lock (source) {
                if (!source.CanSeek) throw new IOException("The Wwise source stream cannot seek to media data.");
                var originalPosition = source.Position;
                try {
                    source.Position = entry.Offset;
                    using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    var remaining = entry.Size;
                    var buffer = new byte[Math.Min(64 * 1024, Math.Max(entry.Size, 1))];
                    while (remaining > 0) {
                        var read = source.Read(buffer, 0, Math.Min(buffer.Length, remaining));
                        if (read == 0) throw new EndOfStreamException($"Media {entry.Id} is truncated.");
                        target.Write(buffer, 0, read);
                        remaining -= read;
                    }
                } finally {
                    source.Position = originalPosition;
                }
            }
        }
    }

    private void PlaySelected()
    {
        var entry = GetSelectedEntry();
        if (entry == null) {
            SetStatus("Select a WEM row first.");
            return;
        }
        if (entry.Type == WwiseAudioEntryType.EmbeddedBank) {
            SetStatus("Select a WEM entry. Embedded banks are not audio streams.");
            return;
        }
        if (!OperatingSystem.IsWindows()) {
            SetStatus("In-editor audio preview currently requires Windows.");
            return;
        }
        if (!File.Exists(decoderPath)) {
            SetStatus("vgmstream-cli.exe was not found. Choose it with the button above.");
            return;
        }

        StopPreview();
        var generation = Interlocked.Increment(ref previewGeneration);
        var cancellation = new CancellationTokenSource();
        var tempDirectory = Path.Combine(Path.GetTempPath(), "REE-Content-Editor", "Wwise", Guid.NewGuid().ToString("N"));
        lock (stateLock) {
            previewCancellation = cancellation;
            activePreviewDirectory = tempDirectory;
        }
        SetStatus($"Decoding media {entry.Id}…");
        var playbackVolumePercent = previewVolumePercent;

        _ = Task.Run(async () => {
            var keepFiles = false;
            Process? process = null;
            try {
                Directory.CreateDirectory(tempDirectory);
                var wemPath = Path.Combine(tempDirectory, entry.Id + ".wem");
                var wavPath = Path.Combine(tempDirectory, entry.Id + ".wav");
                CopyEntryTo(entry, wemPath);
                cancellation.Token.ThrowIfCancellationRequested();

                var startInfo = new ProcessStartInfo {
                    FileName = decoderPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(decoderPath) ?? AppContext.BaseDirectory,
                };
                startInfo.ArgumentList.Add("-D");
                startInfo.ArgumentList.Add("2");
                startInfo.ArgumentList.Add("-o");
                startInfo.ArgumentList.Add(wavPath);
                startInfo.ArgumentList.Add(wemPath);
                process = new Process { StartInfo = startInfo };
                lock (stateLock) {
                    if (generation != previewGeneration || cancellation.IsCancellationRequested) throw new OperationCanceledException();
                    if (!process.Start()) throw new InvalidOperationException("Could not start vgmstream-cli.exe.");
                    activeDecoder = process;
                }
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();
                using var registration = cancellation.Token.Register(() => {
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                });
                await process.WaitForExitAsync(cancellation.Token);
                await Task.WhenAll(stdoutTask, stderrTask);
                if (process.ExitCode != 0) {
                    var error = (await stderrTask).Trim();
                    throw new InvalidOperationException(string.IsNullOrEmpty(error) ? "vgmstream could not decode this WEM." : error);
                }

                ApplyPreviewVolume(wavPath, playbackVolumePercent);
                lock (stateLock) {
                    if (generation != previewGeneration || cancellation.IsCancellationRequested) throw new OperationCanceledException();
                    if (!NativeWavePlayer.Play(wavPath)) throw new InvalidOperationException("Windows could not play the decoded WAV.");
                    activeDecoder = null;
                    keepFiles = true;
                }
                SetStatus($"Playing media {entry.Id}");
            } catch (OperationCanceledException) {
                // The user stopped playback or selected another media item.
            } catch (Exception e) {
                SetStatus("Preview failed: " + e.Message);
                Logger.Error(e, "Failed to preview Wwise media");
            } finally {
                lock (stateLock) {
                    if (ReferenceEquals(activeDecoder, process)) activeDecoder = null;
                    if (ReferenceEquals(previewCancellation, cancellation)) previewCancellation = null;
                }
                if (!keepFiles) DeletePreviewFiles(tempDirectory);
                process?.Dispose();
                cancellation.Dispose();
            }
        });
    }

    private void PlayEntry(int index)
    {
        selectedIndex = index;
        PlaySelected();
    }

    private void PrepareEventPreview(uint eventId, bool autoPlayWhenReady = false, bool logErrors = true)
    {
        if (!OperatingSystem.IsWindows()) {
            SetStatus("Event preview currently requires Windows.");
            return;
        }
        if (!File.Exists(wwiserPath)) {
            SetStatus("Event preview needs optional WWiser. Choose wwiser.pyz under Optional names and preview tools.");
            return;
        }
        if (!File.Exists(decoderPath)) {
            SetStatus("vgmstream-cli.exe was not found. Choose it before previewing an Event.");
            return;
        }
        var pythonPath = FindDefaultPythonPath();
        if (!File.Exists(pythonPath)) {
            SetStatus("Python was not found. Install Python or add python.exe to PATH.");
            return;
        }

        StopPreview();
        var generation = Interlocked.Increment(ref previewGeneration);
        var cancellation = new CancellationTokenSource();
        var tempDirectory = Path.Combine(Path.GetTempPath(), "REE-Content-Editor", "Wwise", Guid.NewGuid().ToString("N"));
        var openFiles = workspace.ResourceManager.GetOpenFiles().ToArray();
        var selectedMediaBankPath = companionMediaBankPath;
        lock (stateLock) {
            previewCancellation = cancellation;
            activePreviewDirectory = tempDirectory;
            eventPreviewBusy = true;
            eventPreviewVariants = [];
            eventPreviewVariantSourceIds = [];
            eventPreviewVariantUsesPck = [];
            eventPreviewForId = null;
            selectedEventPreviewVariant = 0;
        }
        SetStatus($"Building Event {eventId} preview…");

        _ = Task.Run(async () => {
            var keepFiles = false;
            Process? process = null;
            try {
                Directory.CreateDirectory(tempDirectory);
                var bankPath = GetWwiseBankPath(tempDirectory);
                var inputBanks = new List<string>();
                inputBanks.AddRange(FindInitBankPaths(bankPath, tempDirectory, openFiles));
                string? selectedMediaPackagePath = null;
                if (!string.IsNullOrWhiteSpace(selectedMediaBankPath)
                    && File.Exists(selectedMediaBankPath)
                    && IsAllowedAnimationCompanionPath(selectedMediaBankPath)
                    && IsSoundBankFile(selectedMediaBankPath)) {
                    inputBanks.Add(selectedMediaBankPath);
                }
                if (companionMediaBankHandle != null && !ReferenceEquals(companionMediaBankHandle, Handle)) {
                    var mediaInputDirectory = Path.Combine(tempDirectory, "input");
                    Directory.CreateDirectory(mediaInputDirectory);
                    var mediaFilename = Path.GetFileName(companionMediaBankHandle.TargetPath ?? companionMediaBankHandle.Filepath);
                    if (string.IsNullOrWhiteSpace(mediaFilename)) mediaFilename = "companion-media.bnk";
                    var mediaInputPath = Path.Combine(mediaInputDirectory, "companion-" + mediaFilename);
                    CopyWholeHandleTo(companionMediaBankHandle, mediaInputPath);
                    inputBanks.Add(mediaInputPath);
                    selectedMediaBankPath = mediaInputPath;
                }
                if (companionMediaPackageHandle != null && !ReferenceEquals(companionMediaPackageHandle, Handle)) {
                    var mediaInputDirectory = Path.Combine(tempDirectory, "input");
                    Directory.CreateDirectory(mediaInputDirectory);
                    var packageFilename = Path.GetFileName(companionMediaPackageHandle.TargetPath ?? companionMediaPackageHandle.Filepath);
                    if (string.IsNullOrWhiteSpace(packageFilename)) packageFilename = "companion-media.pck";
                    selectedMediaPackagePath = Path.Combine(mediaInputDirectory, "companion-" + packageFilename);
                    CopyWholeHandleTo(companionMediaPackageHandle, selectedMediaPackagePath);
                }
                inputBanks.Add(bankPath);
                var linkedBanks = FindLinkedSoundBankPaths(eventId, tempDirectory, openFiles, inputBanks);
                inputBanks.AddRange(linkedBanks.Paths);

                var recipeDirectory = Path.Combine(tempDirectory, "recipes");
                Directory.CreateDirectory(recipeDirectory);
                var startInfo = new ProcessStartInfo {
                    FileName = pythonPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = tempDirectory,
                };
                startInfo.ArgumentList.Add(wwiserPath);
                startInfo.ArgumentList.Add("-d");
                startInfo.ArgumentList.Add("none");
                startInfo.ArgumentList.Add("-g");
                startInfo.ArgumentList.Add("-gd");
                startInfo.ArgumentList.Add("-gra");
                startInfo.ArgumentList.Add("-gf");
                startInfo.ArgumentList.Add(eventId.ToString());
                startInfo.ArgumentList.Add("-go");
                startInfo.ArgumentList.Add(recipeDirectory);
                if (!string.IsNullOrWhiteSpace(namesPath) && File.Exists(namesPath)) {
                    startInfo.ArgumentList.Add("-nl");
                    startInfo.ArgumentList.Add(namesPath);
                }
                foreach (var inputBank in inputBanks) startInfo.ArgumentList.Add(inputBank);

                process = new Process { StartInfo = startInfo };
                lock (stateLock) {
                    if (generation != previewGeneration || cancellation.IsCancellationRequested) throw new OperationCanceledException();
                    if (!process.Start()) throw new InvalidOperationException("Could not start WWiser.");
                    activeDecoder = process;
                }
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();
                using (cancellation.Token.Register(() => {
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                })) {
                    await process.WaitForExitAsync(cancellation.Token);
                }
                await Task.WhenAll(stdoutTask, stderrTask);
                if (process.ExitCode != 0) {
                    var error = (await stderrTask).Trim();
                    throw new InvalidOperationException(string.IsNullOrEmpty(error) ? "WWiser could not build this Event preview." : error);
                }

                cancellation.Token.ThrowIfCancellationRequested();
                var recipes = Directory.GetFiles(recipeDirectory, "*.txtp", SearchOption.AllDirectories)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (recipes.Length == 0) {
                    var eventObject = linkedBanks.HircObjects.TryGetValue(eventId, out var resolvedEvent)
                        ? resolvedEvent
                        : container?.HircObjects.FirstOrDefault(item => item.TypeCode == 4 && item.Id == eventId);
                    if (eventObject != null) {
                        var actionIds = eventObject.EventActionIds ?? [];
                        var missingActions = actionIds.Where(id => !linkedBanks.HircObjects.ContainsKey(id)).Distinct().ToArray();
                        var targetIds = actionIds
                            .Select(id => linkedBanks.HircObjects.TryGetValue(id, out var action) ? action.TargetId : null)
                            .Where(id => id.HasValue)
                            .Select(id => id!.Value)
                            .Distinct()
                            .ToArray();
                        var missingTargets = targetIds.Where(id => !linkedBanks.HircObjects.ContainsKey(id)).ToArray();
                        var reason = missingActions.Length > 0
                            ? $"{missingActions.Length}/{actionIds.Length} Event action object(s) were not found in the supplied or linked sound banks (IDs: {string.Join(", ", missingActions)})."
                            : missingTargets.Length > 0
                                ? $"The Event's action targets were not found in the supplied or linked sound banks (IDs: {string.Join(", ", missingTargets)})."
                                : $"The Event and its action targets are present across {inputBanks.Count} supplied sound bank(s), but WWiser produced no playable .txtp; it may depend on unsupported bank logic.";
                        throw new InvalidOperationException($"Event {eventId} exists in {Path.GetFileName(Handle.Filepath)}, but WWiser generated no playable preview. {reason}");
                    }
                    throw new InvalidOperationException($"WWiser did not find Event {eventId} in {Path.GetFileName(Handle.Filepath)}.");
                }
                if (recipes.Length > 128) throw new InvalidOperationException($"Event {eventId} produced {recipes.Length} preview variants. Narrow its Switch/State values before previewing.");

                var mediaByRecipe = recipes.Select(path => WwiseMediaIdRegex.Matches(File.ReadAllText(path))
                    .Select(match => ulong.Parse(match.Groups["id"].Value, System.Globalization.CultureInfo.InvariantCulture))
                    .Distinct()
                    .ToArray()).ToArray();
                var requiredMediaIds = mediaByRecipe.SelectMany(ids => ids).ToHashSet();
                if (requiredMediaIds.Count == 0) {
                    var recipeSummary = string.Join(" | ", recipes.Take(3).Select(path => {
                        var openingLines = File.ReadLines(path).Take(4).Select(line => line.Trim()).Where(line => line.Length > 0);
                        return Path.GetFileName(path) + ": " + string.Join("; ", openingLines);
                    }));
                    throw new InvalidOperationException(
                        "WWiser produced preview recipes, but REE CE could not find numeric WEM IDs in them. " +
                        "The BNK supplies Event logic; the matching PCK supplies audio only after those WEM IDs are resolved. " +
                        $"Recipe sample: {recipeSummary}");
                }

                var otherMedia = FindOpenMedia(requiredMediaIds, openFiles, selectedMediaBankPath, selectedMediaPackagePath);
                var pckMediaIds = otherMedia
                    .Where(pair => IsPckMediaSource(pair.Value))
                    .Select(pair => pair.Key)
                    .ToHashSet();
                var wemDirectory = Path.Combine(tempDirectory, "wem");
                Directory.CreateDirectory(wemDirectory);
                foreach (var mediaId in requiredMediaIds) {
                    cancellation.Token.ThrowIfCancellationRequested();
                    var output = Path.Combine(wemDirectory, mediaId + ".wem");
                    var bankEntry = container!.Entries.FirstOrDefault(entry => entry.Id == mediaId && entry.Type != WwiseAudioEntryType.EmbeddedBank);
                    if (otherMedia.TryGetValue(mediaId, out var source) && IsPckMediaSource(source)) {
                        // An explicitly selected PCK is authoritative for streamed media,
                        // even when a paired media bank also contains a matching WEM ID.
                        if (source.Handle != null) CopyEntryTo(source.Handle, source.Entry, output);
                        else if (source.FilePath != null) CopyEntryTo(source.FilePath, source.Entry, output);
                        else throw new InvalidOperationException($"Media {mediaId} has no readable PCK source.");
                    } else if (bankEntry != null) {
                        CopyEntryTo(bankEntry, output);
                    } else if (otherMedia.TryGetValue(mediaId, out source)) {
                        if (source.Handle != null) CopyEntryTo(source.Handle, source.Entry, output);
                        else if (source.FilePath != null) CopyEntryTo(source.FilePath, source.Entry, output);
                        else throw new InvalidOperationException($"Media {mediaId} has no readable source.");
                    } else {
                        var selectedMediaLabel = string.IsNullOrWhiteSpace(selectedMediaBankPath)
                            ? "the selected media bank"
                            : $"'{Path.GetFileName(selectedMediaBankPath)}'";
                        throw new InvalidOperationException($"Media {mediaId} was not found in this bank, {selectedMediaLabel}, or any open Wwise PCK/media bank. Choose the matching media bank and preview the Event again.");
                    }
                }

                var readyRecipes = new List<string>();
                var readySourceIds = new List<string>();
                var readyRecipeUsesPck = new List<bool>();
                var packageMediaIds = requiredMediaIds.Where(pckMediaIds.Contains).Order().ToArray();
                if (packageMediaIds.Length > 0) {
                    // A PCK-backed Event preview is for auditioning its audio, not recreating
                    // Wwise's container/switch/loop graph. WWiser's TXTP directives override
                    // vgmstream's -i option, so decode each referenced package WEM directly.
                    foreach (var mediaId in packageMediaIds) {
                        cancellation.Token.ThrowIfCancellationRequested();
                        readyRecipes.Add(Path.Combine(wemDirectory, mediaId + ".wem"));
                        readySourceIds.Add(mediaId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        readyRecipeUsesPck.Add(true);
                    }
                } else {
                    for (var i = 0; i < recipes.Length; i++) {
                        cancellation.Token.ThrowIfCancellationRequested();
                        var lines = File.ReadAllLines(recipes[i]);
                        for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++) {
                            var match = WwiseMediaIdRegex.Match(lines[lineIndex]);
                            if (!match.Success) continue;
                            var mediaId = ulong.Parse(match.Groups["id"].Value, System.Globalization.CultureInfo.InvariantCulture);
                            var firstFlag = lines[lineIndex].IndexOf('#');
                            var flags = firstFlag >= 0 && firstFlag < match.Index ? lines[lineIndex][firstFlag..match.Index].Trim() : "";
                            flags = Regex.Replace(flags, @"\s*#s\d+\b", "", RegexOptions.IgnoreCase).Trim();
                            lines[lineIndex] = $"wem/{mediaId}.wem" + (flags.Length == 0 ? "" : " " + flags);
                        }
                        var readyPath = Path.Combine(tempDirectory, $"event-{eventId}-variant-{i + 1}.txtp");
                        File.WriteAllLines(readyPath, lines);
                        readyRecipes.Add(readyPath);
                        readySourceIds.Add(mediaByRecipe[i].Length == 0 ? "" : string.Join(", ", mediaByRecipe[i]));
                        readyRecipeUsesPck.Add(false);
                    }
                }

                lock (stateLock) {
                    if (generation != previewGeneration || cancellation.IsCancellationRequested) throw new OperationCanceledException();
                    eventPreviewVariants = readyRecipes.ToArray();
                    eventPreviewVariantSourceIds = readySourceIds.ToArray();
                    eventPreviewVariantUsesPck = readyRecipeUsesPck.ToArray();
                    eventPreviewForId = eventId;
                    selectedEventPreviewVariant = 0;
                }
                TaskCompletionSource<string[]>? completion;
                lock (stateLock) {
                    completion = eventPreviewBuildCompletion;
                    eventPreviewBuildCompletion = null;
                }
                completion?.TrySetResult(readyRecipes.ToArray());
                keepFiles = true;
                SetStatus($"Event {eventId}: {readyRecipes.Count} preview(s) ready.");
                if (autoPlayWhenReady) PlaySelectedEventPreview(eventId, 0, readyRecipes.ToArray());
            } catch (OperationCanceledException) {
                TaskCompletionSource<string[]>? completion;
                lock (stateLock) {
                    completion = eventPreviewBuildCompletion;
                    eventPreviewBuildCompletion = null;
                }
                completion?.TrySetCanceled();
                // The user stopped the preview or closed the editor.
            } catch (Exception e) {
                TaskCompletionSource<string[]>? completion;
                lock (stateLock) {
                    completion = eventPreviewBuildCompletion;
                    eventPreviewBuildCompletion = null;
                }
                completion?.TrySetException(e);
                SetStatus("Event preview failed: " + e.Message);
                if (logErrors) Logger.Error(e, "Failed to build a Wwise Event preview");
            } finally {
                lock (stateLock) {
                    if (ReferenceEquals(activeDecoder, process)) activeDecoder = null;
                    if (ReferenceEquals(previewCancellation, cancellation)) previewCancellation = null;
                    if (generation == previewGeneration) eventPreviewBusy = false;
                }
                if (!keepFiles) DeletePreviewFiles(tempDirectory);
                process?.Dispose();
                cancellation.Dispose();
            }
        });
    }

    private void PlaySelectedEventPreview(uint eventId, int variantIndex, string[] recipes)
    {
        if (variantIndex < 0 || variantIndex >= recipes.Length) return;
        bool ignoreLoopPoints;
        lock (stateLock) {
            ignoreLoopPoints = eventPreviewForId == eventId
                && variantIndex < eventPreviewVariantUsesPck.Length
                && eventPreviewVariantUsesPck[variantIndex];
        }
        PlayEventPreview(eventId, recipes[variantIndex], ignoreLoopPoints);
    }

    private void PlayEventPreview(uint eventId, string recipePath, bool ignoreLoopPoints)
    {
        if (!File.Exists(decoderPath) || !File.Exists(recipePath)) {
            SetStatus("The selected Event preview or vgmstream executable is no longer available.");
            return;
        }
        if (string.IsNullOrWhiteSpace(activePreviewDirectory)) {
            SetStatus("Build the Event preview first.");
            return;
        }

        CancellationTokenSource? previousCancellation;
        Process? previousProcess;
        lock (stateLock) {
            Interlocked.Increment(ref previewGeneration);
            previousCancellation = previewCancellation;
            previousProcess = activeDecoder;
            previewCancellation = null;
            activeDecoder = null;
        }
        try { previousCancellation?.Cancel(); } catch (ObjectDisposedException) { }
        try { if (previousProcess != null && !previousProcess.HasExited) previousProcess.Kill(entireProcessTree: true); } catch { }
        if (OperatingSystem.IsWindows()) NativeWavePlayer.Stop();

        var generation = Interlocked.Increment(ref previewGeneration);
        var cancellation = new CancellationTokenSource();
        var tempDirectory = activePreviewDirectory;
        var wavPath = Path.Combine(tempDirectory, $"event-{eventId}-preview.wav");
        lock (stateLock) {
            previewCancellation = cancellation;
            eventPreviewBusy = true;
        }
        SetStatus($"Decoding Event {eventId}…");
        var playbackVolumePercent = previewVolumePercent;

        _ = Task.Run(async () => {
            Process? process = null;
            try {
                var startInfo = new ProcessStartInfo {
                    FileName = decoderPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(decoderPath) ?? AppContext.BaseDirectory,
                };
                startInfo.ArgumentList.Add("-D");
                startInfo.ArgumentList.Add("2");
                if (ignoreLoopPoints) startInfo.ArgumentList.Add("-i");
                startInfo.ArgumentList.Add("-o");
                startInfo.ArgumentList.Add(wavPath);
                startInfo.ArgumentList.Add(recipePath);
                process = new Process { StartInfo = startInfo };
                lock (stateLock) {
                    if (generation != previewGeneration || cancellation.IsCancellationRequested) throw new OperationCanceledException();
                    if (!process.Start()) throw new InvalidOperationException("Could not start vgmstream-cli.exe.");
                    activeDecoder = process;
                }
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();
                using (cancellation.Token.Register(() => {
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                })) {
                    await process.WaitForExitAsync(cancellation.Token);
                }
                await Task.WhenAll(stdoutTask, stderrTask);
                if (process.ExitCode != 0) {
                    var error = (await stderrTask).Trim();
                    throw new InvalidOperationException(string.IsNullOrEmpty(error) ? "vgmstream could not decode this Event." : error);
                }

                ApplyPreviewVolume(wavPath, playbackVolumePercent);
                lock (stateLock) {
                    if (generation != previewGeneration || cancellation.IsCancellationRequested) throw new OperationCanceledException();
                    if (!NativeWavePlayer.Play(wavPath)) throw new InvalidOperationException("Windows could not play the decoded Event WAV.");
                    activeDecoder = null;
                }
                SetStatus($"Playing Event {eventId}");
            } catch (OperationCanceledException) {
                // The user stopped playback or closed the editor.
            } catch (Exception e) {
                SetStatus("Event playback failed: " + e.Message);
                Logger.Error(e, "Failed to play a Wwise Event preview");
            } finally {
                lock (stateLock) {
                    if (ReferenceEquals(activeDecoder, process)) activeDecoder = null;
                    if (ReferenceEquals(previewCancellation, cancellation)) previewCancellation = null;
                    if (generation == previewGeneration) eventPreviewBusy = false;
                }
                process?.Dispose();
                cancellation.Dispose();
            }
        });
    }

    private string GetWwiseBankPath(string tempDirectory)
    {
        if (Handle.HandleType == FileHandleType.Disk && Path.IsPathFullyQualified(Handle.Filepath) && File.Exists(Handle.Filepath)) return Handle.Filepath;
        var inputDirectory = Path.Combine(tempDirectory, "input");
        Directory.CreateDirectory(inputDirectory);
        var filename = Path.GetFileName(Handle.Filepath);
        if (string.IsNullOrWhiteSpace(filename) || filename.Contains("://", StringComparison.Ordinal)) filename = "event-bank.bnk";
        foreach (var invalid in Path.GetInvalidFileNameChars()) filename = filename.Replace(invalid, '_');
        if (!filename.Contains(".bnk", StringComparison.OrdinalIgnoreCase) && !filename.Contains(".sbnk", StringComparison.OrdinalIgnoreCase)) filename += ".bnk";
        var outputPath = Path.Combine(inputDirectory, filename);
        lock (streamLock) {
            var source = Handle.Stream;
            if (!source.CanSeek) throw new IOException("The Wwise bank stream cannot be copied for Event preview.");
            var originalPosition = source.Position;
            try {
                source.Position = 0;
                using var target = File.Create(outputPath);
                source.CopyTo(target);
            } finally {
                source.Position = originalPosition;
            }
        }
        return outputPath;
    }

    private IEnumerable<string> FindInitBankPaths(string bankPath, string tempDirectory, IReadOnlyList<FileHandle> openFiles)
    {
        string? GetUsablePath(FileHandle candidate, string prefix)
        {
            if (ReferenceEquals(candidate, Handle)) return null;
            lock (candidate.Stream) {
                var position = candidate.Stream.CanSeek ? candidate.Stream.Position : 0;
                try {
                    if (!WwiseAudioContainer.TryDetect(candidate.Stream, out var type) || type != WwiseContainerType.SoundBank) return null;
                } finally {
                    if (candidate.Stream.CanSeek) candidate.Stream.Position = position;
                }
            }
            if (candidate.HandleType == FileHandleType.Disk && File.Exists(candidate.Filepath)) return candidate.Filepath;
            var inputDirectory = Path.Combine(tempDirectory, "input");
            Directory.CreateDirectory(inputDirectory);
            var filename = Path.GetFileName(candidate.TargetPath ?? candidate.Filepath);
            if (string.IsNullOrWhiteSpace(filename)) filename = "init.bnk";
            var destination = Path.Combine(inputDirectory, prefix + "-" + filename);
            CopyWholeHandleTo(candidate, destination);
            return destination;
        }

        var directory = Path.GetDirectoryName(bankPath);
        if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory)) {
            foreach (var candidate in Directory.EnumerateFiles(directory, "init*", SearchOption.TopDirectoryOnly)) {
                if (IsSoundBankFile(candidate)) return [candidate];
            }
        }

        foreach (var target in workspace.ResourceManager.GetBundleFilesByFormats(KnownFileFormats.SoundBank)) {
            if (!Path.GetFileName(target).StartsWith("init", StringComparison.OrdinalIgnoreCase)) continue;
            if (!workspace.ResourceManager.TryResolveGameFile(target, out var handle) || ReferenceEquals(handle, Handle)) continue;
            lock (handle.Stream) {
                if (!WwiseAudioContainer.TryDetect(handle.Stream, out var type) || type != WwiseContainerType.SoundBank) continue;
            }
            if (handle.HandleType == FileHandleType.Disk && File.Exists(handle.Filepath)) return [handle.Filepath];
            var inputDirectory = Path.Combine(tempDirectory, "input");
            Directory.CreateDirectory(inputDirectory);
            var filename = Path.GetFileName(target);
            if (string.IsNullOrWhiteSpace(filename)) filename = "init.bnk";
            var path = Path.Combine(inputDirectory, "bundle-" + filename);
            CopyWholeHandleTo(handle, path);
            return [path];
        }

        foreach (var handle in openFiles) {
            if (ReferenceEquals(handle, Handle) || !Path.GetFileName(handle.Filepath).StartsWith("init", StringComparison.OrdinalIgnoreCase)) continue;
            lock (handle.Stream) {
                if (!WwiseAudioContainer.TryDetect(handle.Stream, out var type) || type != WwiseContainerType.SoundBank) continue;
            }
            if (handle.HandleType == FileHandleType.Disk && File.Exists(handle.Filepath)) return [handle.Filepath];
            var inputDirectory = Path.Combine(tempDirectory, "input");
            Directory.CreateDirectory(inputDirectory);
            var filename = Path.GetFileName(handle.Filepath);
            if (string.IsNullOrWhiteSpace(filename)) filename = "init.bnk";
            var path = Path.Combine(inputDirectory, "companion-" + filename);
            CopyWholeHandleTo(handle, path);
            return [path];
        }

        // The sound bank can be in a user Bundle while its game's Init bank remains packed in the original game PAK.
        // WWiser needs Init bus objects to resolve some Events, so try the sibling resource through the game file resolver.
        var sourceTargetPath = Handle.TargetPath ?? Handle.Filepath;
        var sourceDirectory = Path.GetDirectoryName(sourceTargetPath);
        if (!string.IsNullOrWhiteSpace(sourceDirectory)) {
            foreach (var extension in new[] { "bnk", "sbnk" }) {
                var candidate = Path.Combine(sourceDirectory, "init." + extension);
                if (workspace.ResourceManager.TryResolveGameFile(candidate, out var initHandle)
                    && GetUsablePath(initHandle, "game-init") is string initPath) return [initPath];
            }
        }

        var initTargets = (workspace.Env.ListFile?.FilterAllFiles("**/init*.bnk*") ?? [])
            .Concat(workspace.Env.ListFile?.FilterAllFiles("**/init*.sbnk*") ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(target => string.Equals(Path.GetDirectoryName(target), sourceDirectory, StringComparison.OrdinalIgnoreCase));
        foreach (var target in initTargets) {
            if (workspace.ResourceManager.TryResolveGameFile(target, out var initHandle)
                && GetUsablePath(initHandle, "game-init") is string initPath) return [initPath];
        }
        return [];
    }

    private (List<string> Paths, Dictionary<uint, WwiseHircObject> HircObjects) FindLinkedSoundBankPaths(
        uint eventId,
        string tempDirectory,
        IReadOnlyList<FileHandle> openFiles,
        IReadOnlyList<string> suppliedBankPaths)
    {
        var linkedPaths = new List<string>();
        var hircObjects = new Dictionary<uint, WwiseHircObject>();
        if (container != null) {
            foreach (var item in container.HircObjects) hircObjects.TryAdd(item.Id, item);
        }

        var suppliedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in suppliedBankPaths) {
            if (string.IsNullOrWhiteSpace(path)) continue;
            suppliedPaths.Add(NormalizeBankPath(path));
            if (!File.Exists(path)) continue;
            try {
                using var stream = File.OpenRead(path);
                if (!WwiseAudioContainer.TryDetect(stream, out var type) || type != WwiseContainerType.SoundBank) continue;
                foreach (var item in WwiseAudioContainer.Read(stream).HircObjects) hircObjects.TryAdd(item.Id, item);
            } catch (Exception e) {
                Logger.Debug(e, $"Could not inspect supplied Wwise bank {path} for linked Event objects");
            }
        }

        if (!hircObjects.TryGetValue(eventId, out var eventObject) || eventObject.EventActionIds == null) {
            return (linkedPaths, hircObjects);
        }

        var requiredIds = new HashSet<uint>(eventObject.EventActionIds);
        foreach (var actionId in eventObject.EventActionIds) {
            if (hircObjects.TryGetValue(actionId, out var action) && action.TargetId is uint targetId) requiredIds.Add(targetId);
        }

        var bundleTargets = workspace.ResourceManager.GetBundleFilesByFormats(KnownFileFormats.SoundBank)
            .Where(target => !Path.GetFileName(target).StartsWith("init", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(target => IsSameBankDirectory(target, Handle.TargetPath ?? Handle.Filepath))
            .ThenByDescending(target => IsSameBankCategory(target, Handle.TargetPath ?? Handle.Filepath))
            .ToArray();
        var bundleTargetsSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var copiedIndex = 0;

        bool InspectBank(WwiseAudioContainer candidate)
            => InspectObjects(candidate.HircObjects);

        bool InspectObjects(IEnumerable<WwiseHircObject> objects)
        {
            var unresolvedMatches = objects
                .Where(item => requiredIds.Contains(item.Id) && !hircObjects.ContainsKey(item.Id))
                .ToArray();
            if (unresolvedMatches.Length == 0) return false;

            foreach (var item in objects) hircObjects.TryAdd(item.Id, item);
            foreach (var item in unresolvedMatches) {
                if (item.TargetId is uint targetId) requiredIds.Add(targetId);
            }
            return true;
        }

        bool DependenciesResolved() => requiredIds.All(hircObjects.ContainsKey);

        foreach (var cachedBank in linkedSoundBankCache) {
            if (DependenciesResolved()) break;
            if (!InspectObjects(cachedBank.Objects.Values)) continue;
            linkedPaths.Add(CopyOrReferenceBankHandle(cachedBank.Handle, tempDirectory, "cached", copiedIndex++));
            suppliedPaths.Add(NormalizeBankPath(cachedBank.Handle.TargetPath ?? cachedBank.Handle.Filepath));
        }

        foreach (var handle in openFiles) {
            if (DependenciesResolved()) break;
            if (ReferenceEquals(handle, Handle) || handle.Format.format != KnownFileFormats.SoundBank) continue;
            if (!IsAllowedAnimationCompanionHandle(handle)) continue;
            var identity = handle.TargetPath ?? handle.Filepath;
            if (suppliedPaths.Contains(NormalizeBankPath(identity))) continue;

            try {
                WwiseAudioContainer candidate;
                lock (handle.Stream) {
                    if (!WwiseAudioContainer.TryDetect(handle.Stream, out var type) || type != WwiseContainerType.SoundBank) continue;
                    candidate = WwiseAudioContainer.Read(handle.Stream);
                }
                if (!InspectBank(candidate)) continue;
                linkedSoundBankCache.Add((handle, candidate.HircObjectsById));
                linkedPaths.Add(CopyOrReferenceBankHandle(handle, tempDirectory, "open", copiedIndex++));
                suppliedPaths.Add(NormalizeBankPath(identity));
            } catch (Exception e) {
                Logger.Debug(e, $"Could not inspect open Wwise bank {identity} for linked Event objects");
            }
        }

        foreach (var target in bundleTargets) {
            if (DependenciesResolved()) break;
            if (!bundleTargetsSeen.Add(target) || suppliedPaths.Contains(NormalizeBankPath(target))) continue;
            if (!workspace.ResourceManager.TryResolveGameFile(target, out var handle) || ReferenceEquals(handle, Handle)) continue;

            try {
                WwiseAudioContainer candidate;
                lock (handle.Stream) {
                    if (!WwiseAudioContainer.TryDetect(handle.Stream, out var type) || type != WwiseContainerType.SoundBank) continue;
                    candidate = WwiseAudioContainer.Read(handle.Stream);
                }
                if (!InspectBank(candidate)) continue;
                linkedSoundBankCache.Add((handle, candidate.HircObjectsById));
                linkedPaths.Add(CopyOrReferenceBankHandle(handle, tempDirectory, "bundle", copiedIndex++));
                suppliedPaths.Add(NormalizeBankPath(target));
            } catch (Exception e) {
                Logger.Debug(e, $"Could not inspect bundled Wwise bank {target} for linked Event objects");
            }
        }

        // A linked Action may reveal another required object in a bank visited earlier.
        if (!DependenciesResolved()) {
            foreach (var target in bundleTargets) {
                if (DependenciesResolved()) break;
                if (suppliedPaths.Contains(NormalizeBankPath(target))) continue;
                if (!workspace.ResourceManager.TryResolveGameFile(target, out var handle) || ReferenceEquals(handle, Handle)) continue;
                try {
                    WwiseAudioContainer candidate;
                    lock (handle.Stream) {
                        if (!WwiseAudioContainer.TryDetect(handle.Stream, out var type) || type != WwiseContainerType.SoundBank) continue;
                        candidate = WwiseAudioContainer.Read(handle.Stream);
                    }
                    if (!InspectBank(candidate)) continue;
                    linkedSoundBankCache.Add((handle, candidate.HircObjectsById));
                    linkedPaths.Add(CopyOrReferenceBankHandle(handle, tempDirectory, "linked", copiedIndex++));
                    suppliedPaths.Add(NormalizeBankPath(target));
                } catch (Exception e) {
                    Logger.Debug(e, $"Could not inspect bundled Wwise bank {target} for linked Event objects");
                }
            }
        }

        return (linkedPaths, hircObjects);
    }

    private static string CopyOrReferenceBankHandle(FileHandle handle, string tempDirectory, string prefix, int index)
    {
        if (handle.HandleType == FileHandleType.Disk && File.Exists(handle.Filepath)) return handle.Filepath;
        var inputDirectory = Path.Combine(tempDirectory, "input");
        Directory.CreateDirectory(inputDirectory);
        var filename = Path.GetFileName(handle.TargetPath ?? handle.Filepath);
        if (string.IsNullOrWhiteSpace(filename)) filename = "linked.bnk";
        var path = Path.Combine(inputDirectory, $"{prefix}-{index:D3}-{filename}");
        CopyWholeHandleTo(handle, path);
        return path;
    }

    private static string NormalizeBankPath(string path)
    {
        try { return Path.GetFullPath(path); } catch { return path; }
    }

    private static bool IsSameBankDirectory(string candidate, string bankPath)
        => string.Equals(Path.GetDirectoryName(candidate), Path.GetDirectoryName(bankPath), StringComparison.OrdinalIgnoreCase);

    private static bool IsSameBankCategory(string candidate, string bankPath)
    {
        var candidateName = Path.GetFileName(candidate);
        var bankName = Path.GetFileName(bankPath);
        var bankIsVoice = bankName.Contains("voice", StringComparison.OrdinalIgnoreCase) || bankName.Contains("_vo_", StringComparison.OrdinalIgnoreCase);
        var candidateIsVoice = candidateName.Contains("voice", StringComparison.OrdinalIgnoreCase) || candidateName.Contains("_vo_", StringComparison.OrdinalIgnoreCase);
        return bankIsVoice && candidateIsVoice;
    }

    private static bool IsSoundBankFile(string path)
    {
        try {
            using var stream = File.OpenRead(path);
            return WwiseAudioContainer.TryDetect(stream, out var type) && type == WwiseContainerType.SoundBank;
        } catch {
            return false;
        }
    }

    private Dictionary<ulong, WwiseMediaSource> FindOpenMedia(HashSet<ulong> wantedIds, IReadOnlyList<FileHandle> openFiles, string? selectedMediaBankPath, string? selectedMediaPackagePath = null)
    {
        var result = new Dictionary<ulong, WwiseMediaSource>();
        if (wantedIds.Count == 0) return result;
        if (!string.IsNullOrWhiteSpace(selectedMediaBankPath) && File.Exists(selectedMediaBankPath)) {
            try {
                using var stream = File.OpenRead(selectedMediaBankPath);
                if (WwiseAudioContainer.TryDetect(stream, out var type) && type == WwiseContainerType.SoundBank) {
                    var parsed = WwiseAudioContainer.Read(stream);
                    foreach (var entry in parsed.Entries) {
                        if (wantedIds.Contains(entry.Id) && entry.Type != WwiseAudioEntryType.EmbeddedBank) {
                            result.TryAdd(entry.Id, new WwiseMediaSource(null, selectedMediaBankPath, entry, IsPackage: false));
                        }
                    }
                }
            } catch (Exception e) {
                Logger.Debug(e, $"Could not read selected Event media bank {selectedMediaBankPath}");
            }
        }

        if (!string.IsNullOrWhiteSpace(selectedMediaPackagePath) && File.Exists(selectedMediaPackagePath)) {
            try {
                using var stream = File.OpenRead(selectedMediaPackagePath);
                if (WwiseAudioContainer.TryDetect(stream, out var type) && type == WwiseContainerType.Package) {
                    var parsed = WwiseAudioContainer.Read(stream);
                    foreach (var entry in parsed.Entries) {
                        if (wantedIds.Contains(entry.Id) && entry.Type != WwiseAudioEntryType.EmbeddedBank) {
                            // Prefer the explicitly selected PCK over an ID match in the media BNK.
                            result[entry.Id] = new WwiseMediaSource(null, selectedMediaPackagePath, entry, IsPackage: true);
                        }
                    }
                }
            } catch (Exception e) {
                Logger.Debug(e, $"Could not read selected Event media package {selectedMediaPackagePath}");
            }
        }

        var bundleResolvedPackageMediaIds = new HashSet<ulong>();
        foreach (var packagePath in EnumerateBundleCompanionPackagePaths()) {
            try {
                using var stream = File.OpenRead(packagePath);
                if (!WwiseAudioContainer.TryDetect(stream, out var type) || type != WwiseContainerType.Package) continue;
                foreach (var entry in WwiseAudioContainer.Read(stream).Entries) {
                    if (wantedIds.Contains(entry.Id)
                        && entry.Type != WwiseAudioEntryType.EmbeddedBank
                        && bundleResolvedPackageMediaIds.Add(entry.Id)) {
                        // The ordered Bundle package candidates take priority over same-ID
                        // entries previously found in the paired media bank.
                        result[entry.Id] = new WwiseMediaSource(null, packagePath, entry, IsPackage: true);
                    }
                }
            } catch (Exception e) {
                Logger.Debug(e, $"Could not read matching Wwise PCK from the active Bundle: {packagePath}");
            }
            if (bundleResolvedPackageMediaIds.Count >= wantedIds.Count) break;
        }

        foreach (var handle in openFiles) {
            if (ReferenceEquals(handle, Handle)) continue;
            if (!IsAllowedAnimationCompanionHandle(handle)) continue;
            try {
                WwiseAudioContainer parsed;
                WwiseContainerType parsedType;
                lock (handle.Stream) {
                    if (!WwiseAudioContainer.TryDetect(handle.Stream, out parsedType)) continue;
                    parsed = WwiseAudioContainer.Read(handle.Stream);
                }
                foreach (var entry in parsed.Entries) {
                    if (wantedIds.Contains(entry.Id) && entry.Type != WwiseAudioEntryType.EmbeddedBank) {
                        var source = new WwiseMediaSource(handle, null, entry, parsedType == WwiseContainerType.Package);
                        if (parsedType == WwiseContainerType.Package) {
                            // Open PCK/.spck files are the user's explicit media choice. They
                            // must replace same-ID fallback entries from the paired media BNK.
                            result[entry.Id] = source;
                        } else {
                            result.TryAdd(entry.Id, source);
                        }
                    }
                }
            } catch {
                // An unrelated or unsupported open file is not a valid media source.
            }
        }
        return result;
    }

    private IEnumerable<string> EnumerateBundleCompanionPackagePaths()
    {
        var bundle = workspace.CurrentBundle;
        if (bundle?.HasFiles != true) yield break;
        var bankPath = Handle.TargetPath ?? Handle.Filepath;
        var bankName = Path.GetFileName(bankPath);
        var bankMarker = bankName.IndexOf(".sbnk", StringComparison.OrdinalIgnoreCase);
        if (bankMarker < 0) bankMarker = bankName.IndexOf(".bnk", StringComparison.OrdinalIgnoreCase);
        if (bankMarker < 0) yield break;
        var bankStem = bankName[..bankMarker];

        var packageTargets = workspace.ResourceManager.GetBundleFilesByFormats(KnownFileFormats.SoundPackage)
            .Where(target => {
                var filename = Path.GetFileName(target);
                var marker = GetWwisePackageNameMarker(filename);
                return marker >= 0 && string.Equals(filename[..marker], bankStem, StringComparison.OrdinalIgnoreCase);
            })
            .OrderByDescending(target => target.Replace('\\', '/').Contains("/streaming/", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(target => IsSameBankDirectory(target, bankPath));

        foreach (var target in packageTargets) {
            if (!bundle.TryFindResource(target, out _, out var localPath)) continue;
            var packagePath = workspace.BundleManager.ResolvePathToBundleFile(bundle, localPath);
            if (File.Exists(packagePath)) yield return packagePath;
        }
    }

    private static int GetWwisePackageNameMarker(string filename)
    {
        var marker = filename.IndexOf(".spck", StringComparison.OrdinalIgnoreCase);
        return marker >= 0 ? marker : filename.IndexOf(".pck", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsAllowedAnimationCompanionHandle(FileHandle candidate)
    {
        var activeBundle = workspace.CurrentBundle;
        if (activeBundle == null || !Handle.IsInBundle(workspace, activeBundle)) return true;
        if (candidate.IsInBundle(workspace, activeBundle)) return true;
        return candidate.HandleType == FileHandleType.Disk && !IsInsideGameDirectory(candidate.Filepath);
    }

    private bool IsAllowedAnimationCompanionPath(string path)
    {
        var activeBundle = workspace.CurrentBundle;
        if (activeBundle == null || !Handle.IsInBundle(workspace, activeBundle)) return true;
        try {
            var bundleRoot = Path.GetFullPath(workspace.BundleManager.GetBundleFolder(activeBundle)).NormalizeFilepath().TrimEnd('/') + "/";
            var fullPath = Path.GetFullPath(path).NormalizeFilepath();
            if (fullPath.StartsWith(bundleRoot, StringComparison.OrdinalIgnoreCase)) return true;
        } catch { }
        return Path.IsPathFullyQualified(path) && !IsInsideGameDirectory(path);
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

    private static void CopyWholeHandleTo(FileHandle handle, string path)
    {
        lock (handle.Stream) {
            if (!handle.Stream.CanSeek) throw new IOException("The Wwise source stream cannot seek for Event preview.");
            var originalPosition = handle.Stream.Position;
            try {
                handle.Stream.Position = 0;
                using var target = File.Create(path);
                handle.Stream.CopyTo(target);
            } finally {
                handle.Stream.Position = originalPosition;
            }
        }
    }

    private static void CopyEntryTo(FileHandle handle, WwiseAudioEntry entry, string path) => CopyEntryTo(handle.Stream, entry, path);

    private static void CopyEntryTo(string sourcePath, WwiseAudioEntry entry, string path)
    {
        using var source = File.OpenRead(sourcePath);
        CopyEntryTo(source, entry, path);
    }

    private static void CopyEntryTo(Stream source, WwiseAudioEntry entry, string path)
    {
        lock (source) {
            if (!source.CanSeek) throw new IOException("The Wwise source stream cannot seek to media data.");
            var originalPosition = source.Position;
            try {
                source.Position = entry.Offset;
                using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var remaining = entry.Size;
                var buffer = new byte[Math.Min(64 * 1024, Math.Max(entry.Size, 1))];
                while (remaining > 0) {
                    var read = source.Read(buffer, 0, Math.Min(buffer.Length, remaining));
                    if (read == 0) throw new EndOfStreamException($"Media {entry.Id} is truncated.");
                    target.Write(buffer, 0, read);
                    remaining -= read;
                }
            } finally {
                source.Position = originalPosition;
            }
        }
    }

    private sealed record WwiseMediaSource(FileHandle? Handle, string? FilePath, WwiseAudioEntry Entry, bool IsPackage);

    private static bool IsPckMediaSource(WwiseMediaSource source) => source.IsPackage;

    private void StopPreview()
    {
        CancellationTokenSource? cancellation;
        Process? process;
        string? directory;
        lock (stateLock) {
            Interlocked.Increment(ref previewGeneration);
            cancellation = previewCancellation;
            previewCancellation = null;
            process = activeDecoder;
            activeDecoder = null;
            directory = activePreviewDirectory;
            activePreviewDirectory = null;
            eventPreviewBusy = false;
            eventPreviewVariants = [];
            eventPreviewVariantSourceIds = [];
            eventPreviewVariantUsesPck = [];
            eventPreviewForId = null;
            selectedEventPreviewVariant = 0;
        }
        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        try { if (process != null && !process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        if (OperatingSystem.IsWindows()) NativeWavePlayer.Stop();
        if (process == null) DeletePreviewFiles(directory);
        else _ = Task.Run(async () => {
            try { await process.WaitForExitAsync(); } catch { }
            DeletePreviewFiles(directory);
        });
        SetStatus("Playback stopped.");
    }

    private static void DeletePreviewFiles(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "REE-Content-Editor", "Wwise"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(directory);
        if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return;
        try { Directory.Delete(fullPath, recursive: true); } catch { }
    }

    private void SetStatus(string message)
    {
        lock (stateLock) status = message;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) {
            CancelDurationScan();
            CancelSourceEditorDecode();
            StopPreview();
        }
        base.Dispose(disposing);
    }

    private string GetStatus()
    {
        lock (stateLock) return status;
    }

}

internal static class NativeWavePlayer
{
    private const uint SoundAsync = 0x0001;
    private const uint SoundFilename = 0x00020000;
    private const uint SoundLoop = 0x00000008;

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool PlaySoundNative(string? sound, IntPtr module, uint flags);

    public static bool Play(string path, bool loop = false) => PlaySoundNative(path, IntPtr.Zero, SoundAsync | SoundFilename | (loop ? SoundLoop : 0));
    public static void Stop() => PlaySoundNative(null, IntPtr.Zero, 0);
}
