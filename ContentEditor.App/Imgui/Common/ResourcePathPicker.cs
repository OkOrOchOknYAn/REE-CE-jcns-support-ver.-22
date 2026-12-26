using System.Collections;
using System.Numerics;
using ContentEditor.App.Windowing;
using ContentEditor.Core;
using ContentPatcher;
using ReeLib;
using ReeLib.Il2cpp;

namespace ContentEditor.App.ImguiHandling;

public class ResourcePathPicker : IObjectUIHandler
{
    public FileFilter[]? FileExtensionFilter { get; } = FileFilters.AllFiles;
    public KnownFileFormats[] FileFormats { get; }

    public PathPickerFlags Flags { get; init; } = PathPickerFlags.IngameDefault;

    private ContentWorkspace? workspace;

    [Flags]
    public enum PathPickerFlags
    {
        None = 0,
        /// <summary>
        /// Skips the confirmation buttons when updating the file path, immediately updating the value when a change is made.
        /// </summary>
        NoConfirmation = 1,
        /// <summary>
        /// If set, will show additional warnings in case of potential issues with ingame behavior.
        /// </summary>
        IsPathForIngame = 2,
        /// <summary>
        /// When set, path is expected to be a target path (appsystem/stm/texture.tex.71567213).
        /// Otherwise, path is expected to be a resource path (appsystem/stm/texture.tex).
        /// </summary>
        UseTargetPath = 4,
        /// <summary>
        /// Disable warnings for potentially invalid file formats.
        /// </summary>
        DisableFormatWarning = 8,
        /// <summary>
        /// Hide file content preview / dropdown button.
        /// </summary>
        HideContentPreview = 16,
        /// <summary>
        /// Hide the "Open in new window" button.
        /// </summary>
        HideOpenInWindow = 32,

        IngameDefault = IsPathForIngame,
        IngameDefaultNoConfirm = IsPathForIngame|NoConfirmation,
        EditorOnly = UseTargetPath|NoConfirmation|DisableFormatWarning|HideContentPreview,
        EditorOnlyConfirmed = UseTargetPath|DisableFormatWarning|HideContentPreview,
    }

    public ResourcePathPicker()
    {
        FileFormats = [];
    }

    public ResourcePathPicker(ContentWorkspace? ws, params KnownFileFormats[] allowedFormats)
    {
        workspace = ws;
        var isKnownFormats = (allowedFormats.Length > 1 || allowedFormats.Length == 1 && allowedFormats[0] != KnownFileFormats.Unknown);
        FileFormats = isKnownFormats ? allowedFormats : [];
        if (ws != null && isKnownFormats) {
            var reFormats = allowedFormats.SelectMany(format => ws.Env
                .GetFileExtensionsForFormat(format)
                .Select(ext => new FileFilter(format.ToString(), [$"{ext}.*"])))
                .ToArray();

            var combinedFilter = reFormats.SelectMany(x => x.extensions)
                .Distinct()
                .ToArray();

            if (combinedFilter.Length > 1) {
                FileExtensionFilter = reFormats
                    .Prepend(new FileFilter("Any supported file", combinedFilter))
                    .ToArray();
            } else {
                FileExtensionFilter = reFormats;
            }
        }
    }

    public ResourcePathPicker(ContentWorkspace? ws, FileFilter[] additionalFilters, params KnownFileFormats[] allowedFormats)
    {
        workspace = ws;
        var isKnownFormats = (allowedFormats.Length > 1 || allowedFormats.Length == 1 && allowedFormats[0] != KnownFileFormats.Unknown);
        FileFormats = isKnownFormats ? allowedFormats : [];
        if (ws != null && isKnownFormats) {
            var reFormats = allowedFormats.SelectMany(format => ws.Env
                .GetFileExtensionsForFormat(format)
                .Select(ext => new FileFilter(format.ToString(), [$"{ext}.*"])))
                .ToArray();

            var combinedFilter = reFormats.SelectMany(x => x.extensions)
                .Concat(additionalFilters.SelectMany(x => x.extensions))
                .Distinct()
                .ToArray();

            if (combinedFilter.Length > 1 && !additionalFilters.Any(f => f.extensions.Order().SequenceEqual(combinedFilter.Order()))) {
                FileExtensionFilter = reFormats
                    .Prepend(new FileFilter("Any supported file", combinedFilter))
                    .Concat(additionalFilters)
                    .ToArray();
            } else {
                FileExtensionFilter = reFormats
                    .Concat(additionalFilters)
                    .ToArray();
            }

        } else {
            FileExtensionFilter = additionalFilters;
        }
    }

    public ResourcePathPicker(ContentWorkspace? ws, RszField field)
        : this(ws, Workspace.GetFormatIncludingSubtypes(TypeCache.GetResourceFormat(field.original_type)))
    {
    }

    public void OnIMGUI(UIContext context)
    {
        var currentPath = context.Get<string>();
        var newPath = context.InitFilterDefault(currentPath);
        var ws = workspace ??= context.GetWorkspace();
        var wnd = context.GetNativeWindow();
        var allowPreview = !Flags.HasFlag(PathPickerFlags.HideContentPreview);
        var showPreview = allowPreview && context.StateBool;

        var w = ImGui.CalcItemWidth();
        ImGui.PushID(context.label);

        var x = ImGui.GetCursorPosX();
        if (!Flags.HasFlag(PathPickerFlags.HideOpenInWindow)) {
            ImGui.BeginDisabled(string.IsNullOrEmpty(currentPath) && ws != null);
            if (ImGui.Button($"{AppIcons.SI_WindowOpenNew}")) {
                if (TryResolveResourcePath(ws!, currentPath, FileFormats, out var handle)) {
                    EditorWindow.CurrentWindow?.AddFileEditor(handle, context);
                } else {
                    Logger.Warn("Failed to open file " + currentPath);
                }
            }
            ImguiHelpers.Tooltip(Lang.General.OpenInNewWindow);
            ImGui.SameLine();
            ImGui.EndDisabled();
        }

        if (allowPreview) {
            if (ImguiHelpers.ToggleButton($"{AppIcons.Eye}", ref showPreview, Colors.IconActive)) {
                context.StateBool = showPreview;
            }
            ImguiHelpers.Tooltip(Lang.General.PreviewFile);
            ImGui.SameLine();
        }

        var x2 = ImGui.GetCursorPosX();
        ImGui.SetNextItemWidth(w - (x2 - x));
        ImGui.PopID();

        var changed = Show(context.label, ref currentPath, ref newPath, ref context.ClassnameFilter, ws!, FileFormats, FileExtensionFilter ?? [], Flags, (nativePath) => {
            wnd?.InvokeFromUIThread(() => {
                ApplyPathChange(context, nativePath, wnd);
            });
        });
        if (changed) {
            context.Changed = false;
            context.Filter = currentPath ?? "";
            ApplyPathChange(context, currentPath ?? "");
        } else {
            context.Filter = newPath;
        }
        if (showPreview) {
            if (string.IsNullOrEmpty(currentPath)) {
                ImGui.TextColored(Colors.Note, "File is empty. Enter a valid file path.");
            } else {
                if (context.children.Count == 0) {
                    context.AddChild("", this, new EmbeddedFileHandle(), getter: c => c.parent?.Get<string>() ?? context.Get<string>());
                }
                ImGui.Spacing();
                context.ShowChildrenUI();
            }
        }
    }

    public static bool Show(
        ReadOnlySpan<byte> label,
        ref string currentPath,
        ref string pendingPath,
        ref string searchFilter,
        ContentWorkspace workspace,
        KnownFileFormats[] formats,
        FileFilter[] fileFilters,
        PathPickerFlags flags,
        Action<string>? delayedSaveCallback = null)
    {
        ImGui.PushID(label);
        if (flags.HasFlag(PathPickerFlags.NoConfirmation)) {
            pendingPath = currentPath;
        } else {
            pendingPath ??= currentPath;
        }
        var changed = false;
        var spos = ImGui.GetCursorScreenPos();
        var w = ImGui.CalcItemWidth();
        if (AppImguiHelpers.InputFilepath(label, ref pendingPath, fileFilters, allowOverlap: true)) {
            if (flags.HasFlag(PathPickerFlags.NoConfirmation)) {
                changed = true;
                currentPath = pendingPath;
            }
        }

        if (ImGui.BeginPopupContextItem()) {
            if (!string.IsNullOrWhiteSpace(pendingPath) && ImGui.Selectable("Open file")) {
                ImGui.CloseCurrentPopup();
                if (TryResolveResourcePath(workspace, currentPath, formats, out var newFileHandle)) {
                    EditorWindow.CurrentWindow?.AddFileEditor(newFileHandle);
                } else {
                    Logger.Error("Failed to load file: " + currentPath);
                }
            }
            if (!string.IsNullOrWhiteSpace(pendingPath) && ImGui.Selectable("Extract file ...")) {
                ImGui.CloseCurrentPopup();
                var resolvedPath = workspace.Env.ResolveFilepath(currentPath);
                if (resolvedPath == null) {
                    Logger.Error("File not found: " + currentPath);
                } else {
                    PlatformUtils.ShowSaveFileDialog(
                        initialFile: Path.GetFileName(resolvedPath),
                        filters: [new FileFilter(PathUtils.ParseFileFormat(currentPath).format, currentPath)],
                        callback: (outpath) => {
                            using var file = workspace.Env.FindSingleFile(resolvedPath);
                            using var outfs = File.Create(outpath);
                            file?.CopyTo(outfs);
                        });
                }
            }
            if (workspace.CurrentBundle != null) {
                var saveToB = ImGui.Selectable(Lang.Buttons.SaveToBundle);
                var saveBundleNew = ImGui.Selectable(Lang.Buttons.SaveToBundleNewFile);
                if (saveToB || saveBundleNew) {
                    if (TryResolveResourcePath(workspace, currentPath, formats, out var file)) {
                        var wnd = EditorWindow.CurrentWindow!;
                        SaveFileToBundle(workspace, file, (savePath, localPath, nativePath) => {
                            if (!file.Save(workspace, savePath)) return false;

                            Logger.Info("File saved to " + savePath);
                            delayedSaveCallback?.Invoke(nativePath);
                            return true;
                        }, useNewTargetPath: saveBundleNew, preserveVirtualPath: currentPath);
                    } else {
                        Logger.Error("File could not be found!");
                    }
                }
            }
            if (ImGui.Selectable("Find files ...")) {
                var exts = fileFilters ?? [];
                var extRegex = string.Join("|", exts.SelectMany(e => e.extensions).Distinct()).Replace(".*", "");
                if (exts.Length == 0) {
                    EditorWindow.CurrentWindow!.AddSubwindow(new PakBrowser(workspace, null));
                } else {
                    if (exts.Length > 1) {
                        extRegex = "(?:" + extRegex + ")";
                    }
                    var pattern = workspace.Env.BasePath + "**\\." + extRegex + "\\.**";
                    EditorWindow.CurrentWindow!.AddSubwindow(new PakBrowser(workspace, null) { CurrentDir = pattern });
                }
            }
            ImGui.EndPopup();
        }

        if ((ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem | ImGuiHoveredFlags.AllowWhenOverlappedByItem) || ImGui.IsPopupOpen("Suggestions"))) {
            var bundleFiles = workspace.ResourceManager.GetBundleFilesByFormats(formats);
            if (bundleFiles.Any()) {
                var rect = ImGui.GetItemRectSize();
                var buttonWidth = ImGui.CalcTextSize($"{AppIcons.SI_FolderBrowse}").X + ImGui.GetStyle().ItemSpacing.X;
                var buttonMargin = ImGui.GetStyle().FramePadding.X * 2;
                rect.X = w - ImGui.GetFrameHeight();
                ImGui.SameLine();
                ImGui.SetCursorScreenPos(spos + new Vector2(rect.X, 0));
                if (ImGui.ArrowButton("##btnSuggest"u8, ImGuiDir.Down)) {
                    ImGui.OpenPopup("Suggestions"u8);
                }
                ImGui.SetNextWindowPos(new Vector2(spos.X + buttonWidth + buttonMargin, spos.Y + rect.Y));
                ImGui.SetNextWindowSizeConstraints(new Vector2(rect.X - buttonMargin, ImGui.GetTextLineHeightWithSpacing() * 5), new Vector2(float.MaxValue));
                if (ImGui.BeginPopup("Suggestions"u8)) {
                    ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
                    if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
                    ImGui.InputTextWithHint("##Filter"u8, $"{AppIcons.Search} Filter", ref searchFilter, 100);

                    ImGui.SeparatorText("Suggestions from active bundle"u8);
                    ImGui.SetNextWindowSizeConstraints(new Vector2(0, 0), new Vector2(float.MaxValue, 600));
                    ImGui.BeginChild("##contents"u8, new Vector2(0, 0), ImGuiChildFlags.AutoResizeY);
                    bool matchedAny = false;
                    var shownSuggestions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var suggest in bundleFiles) {
                        var suggestDisplay = flags.HasFlag(PathPickerFlags.UseTargetPath) ? suggest : workspace.Env.GetResourcePath(suggest).ToString();
                        if (!flags.HasFlag(PathPickerFlags.UseTargetPath)) suggestDisplay = PreserveAtResourcePathPrefix(currentPath, suggestDisplay);
                        if (!shownSuggestions.Add(suggestDisplay)) continue;
                        if (!string.IsNullOrEmpty(searchFilter) && !suggestDisplay.Contains(searchFilter)) continue;
                        if (flags.HasFlag(PathPickerFlags.IsPathForIngame) && suggestDisplay.StartsWith("streaming/", StringComparison.OrdinalIgnoreCase)) continue;

                        matchedAny |= true;
                        var isCurrent = suggestDisplay.Equals(currentPath, StringComparison.OrdinalIgnoreCase);
                        if (ImGui.Selectable(suggestDisplay, isCurrent)) {
                            currentPath = pendingPath = suggestDisplay;
                            changed = true;
                            ImGui.CloseCurrentPopup();
                        }

                        if (isCurrent && ImGui.IsWindowAppearing()) ImGui.SetScrollHereY();
                    }
                    if (!matchedAny) {
                        ImGui.TextColored(Colors.Faded, "No matching results"u8);
                    }
                    ImGui.EndChild();
                    ImGui.EndPopup();
                }
            }
        }

        if (!flags.HasFlag(PathPickerFlags.NoConfirmation) && pendingPath != currentPath && (!string.IsNullOrEmpty(pendingPath) || !string.IsNullOrEmpty(currentPath))) {
            if (ImGui.Button("Update path")) {
                currentPath = pendingPath;
                changed = true;
            }
            if (ImguiHelpers.SameLine() && ImGui.Button("Cancel change")) {
                pendingPath = currentPath ?? "";
                changed = true;
            }
        }

        // validate resource file paths
        if (flags.HasFlag(PathPickerFlags.IsPathForIngame) && !flags.HasFlag(PathPickerFlags.UseTargetPath)) {
            if ((Path.IsPathFullyQualified(pendingPath) || PathUtils.ParseFileFormat(pendingPath).version != -1 || pendingPath.Contains("natives/"))) {
                ImGui.TextColored(Colors.Warning, "The given file path may not resolve properly ingame.\nEnsure it's an internal path (without the natives/stm/ part and no file extension version)");
            }
        }

        if (!flags.HasFlag(PathPickerFlags.DisableFormatWarning) && formats.Length > 0 && fileFilters?.Length > 0 && !string.IsNullOrEmpty(currentPath)) {
            var parsed = PathUtils.ParseFileFormat(pendingPath);
            if (!formats.Contains(parsed.format)) {
                ImGui.TextColored(Colors.Warning, "The file may be an incorrect type. Expected file types: " + string.Join(", ", fileFilters.SelectMany(x => x.extensions)).Replace(".*", ""));
            }
        }

        ImGui.PopID();
        return changed;
    }

    internal static bool TryResolveResourcePath(ContentWorkspace workspace, string path, KnownFileFormats[] formats, out FileHandle file)
    {
        file = null!;
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (TryResolveEnglishWwiseBankVariant(workspace, path, formats, out file)) return true;
        if (TryResolveStreamingWwisePackage(workspace, path, formats, out file)) return true;
        if (workspace.ResourceManager.TryResolveGameFile(path, out file)) return true;

        var filename = Path.GetFileName(path.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(filename)) return false;
        var bundle = workspace.CurrentBundle;
        if (bundle?.HasFiles == true) {
            var matchingTargets = workspace.ResourceManager.GetBundleFilesByFormats(formats)
                .Where(target => string.Equals(Path.GetFileName(target.Replace('\\', '/')), filename, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (matchingTargets.Length == 1
                && bundle.TryFindResource(matchingTargets[0], out _, out var localPath)) {
                var bundleFilePath = workspace.BundleManager.ResolvePathToBundleFile(bundle, localPath);
                if (workspace.ResourceManager.TryGetOrLoadFile(bundleFilePath, out var bundleFile)
                    && bundleFile.IsInBundle(workspace, bundle)) {
                    file = bundleFile;
                    return true;
                }
            }
        }

        var openFiles = workspace.ResourceManager.GetOpenFiles()
            .Where(handle => formats.Contains(handle.Format.format))
            .Distinct()
            .ToArray();
        var exactMatches = openFiles.Where(handle =>
            PathEquals(path, handle.TargetPath) || PathEquals(path, handle.Filepath)).ToArray();
        if (exactMatches.Length == 1) {
            file = exactMatches[0];
            return true;
        }

        var filenameMatches = openFiles.Where(handle => string.Equals(
            Path.GetFileName((handle.TargetPath ?? handle.Filepath).Replace('\\', '/')),
            filename,
            StringComparison.OrdinalIgnoreCase)).ToArray();
        if (filenameMatches.Length == 1) {
            file = filenameMatches[0];
            return true;
        }
        return false;
    }

    private static bool TryResolveEnglishWwiseBankVariant(ContentWorkspace workspace, string path, KnownFileFormats[] formats, out FileHandle file)
    {
        file = null!;
        if (!formats.Contains(KnownFileFormats.SoundBank)) return false;
        var requestedFilename = Path.GetFileName(path.Replace('\\', '/'));
        var requestedMarker = GetWwiseBankExtensionIndex(requestedFilename, out var requestedExtension);
        if (requestedMarker < 0 || requestedMarker + requestedExtension.Length != requestedFilename.Length) return false;

        var bundle = workspace.CurrentBundle;
        var requestedStem = requestedFilename[..(requestedMarker + requestedExtension.Length)];
        if (bundle?.HasFiles == true) {
            var englishTargets = workspace.ResourceManager.GetBundleFilesByFormats(KnownFileFormats.SoundBank)
            .Select(target => new { Target = target, Filename = Path.GetFileName(target.Replace('\\', '/')) })
            .Where(item => {
                var marker = GetWwiseBankExtensionIndex(item.Filename, out var extension);
                return marker >= 0
                    && string.Equals(item.Filename[..(marker + extension.Length)], requestedStem, StringComparison.OrdinalIgnoreCase)
                    && TryGetEnglishBankLanguagePriority(item.Filename, marker + extension.Length, out _);
            })
            .Select(item => {
                var marker = GetWwiseBankExtensionIndex(item.Filename, out var extension);
                TryGetEnglishBankLanguagePriority(item.Filename, marker + extension.Length, out var priority);
                return (item.Target, Priority: priority);
            })
            .OrderBy(item => item.Priority)
            .ThenBy(item => item.Target, StringComparer.OrdinalIgnoreCase)
            .ToArray();

            foreach (var candidate in englishTargets) {
                if (!bundle.TryFindResource(candidate.Target, out _, out var localPath)) continue;
                var bundleFilePath = workspace.BundleManager.ResolvePathToBundleFile(bundle, localPath);
                if (!workspace.ResourceManager.TryGetOrLoadFile(bundleFilePath, out var bundleFile)
                    || !bundleFile.IsInBundle(workspace, bundle)) continue;
                file = bundleFile;
                return true;
            }
        }

        // If the path is a language-neutral reference and no English bank was found in
        // the active Bundle, try the game's own indexed language variants before the
        // generic resolver picks the first locale (which may be German, Japanese, etc.).
        var englishGameVariants = workspace.Env.FindPossibleFilepaths(path)
            .Select(candidate => {
                var filename = Path.GetFileName(candidate.Replace('\\', '/'));
                var marker = GetWwiseBankExtensionIndex(filename, out var extension);
                return (Path: candidate, Filename: filename, Marker: marker, Extension: extension);
            })
            .Where(candidate => candidate.Marker >= 0
                && string.Equals(candidate.Filename[..(candidate.Marker + candidate.Extension.Length)], requestedStem, StringComparison.OrdinalIgnoreCase)
                && TryGetEnglishBankLanguagePriority(candidate.Filename, candidate.Marker + candidate.Extension.Length, out _))
            .Select(candidate => {
                TryGetEnglishBankLanguagePriority(candidate.Filename, candidate.Marker + candidate.Extension.Length, out var priority);
                return (candidate.Path, Priority: priority);
            })
            .OrderBy(candidate => candidate.Priority)
            .ThenBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in englishGameVariants) {
            if (workspace.ResourceManager.TryResolveGameFile(candidate.Path, out file)) return true;
        }
        return false;
    }

    private static bool TryResolveStreamingWwisePackage(ContentWorkspace workspace, string path, KnownFileFormats[] formats, out FileHandle file)
    {
        file = null!;
        if (!formats.Contains(KnownFileFormats.SoundPackage)) return false;

        var requestedFilename = Path.GetFileName(path.Replace('\\', '/'));
        var packageMarker = GetWwisePackageExtensionIndex(requestedFilename, out var packageExtension);
        if (packageMarker < 0 || packageMarker + packageExtension.Length != requestedFilename.Length) return false;
        var requestedStem = requestedFilename[..(packageMarker + packageExtension.Length)];

        var bundle = workspace.CurrentBundle;
        if (bundle?.HasFiles == true) {
            var bundleCandidates = workspace.ResourceManager.GetBundleFilesByFormats(KnownFileFormats.SoundPackage)
                .Where(target => IsStreamingWwisePath(target)
                    && HasWwiseResourceStem(Path.GetFileName(target.Replace('\\', '/')), requestedStem, GetWwisePackageExtensionIndex))
                .OrderBy(target => GetWwiseLanguagePriority(Path.GetFileName(target.Replace('\\', '/'))))
                .ThenBy(target => target, StringComparer.OrdinalIgnoreCase);
            foreach (var target in bundleCandidates) {
                if (!bundle.TryFindResource(target, out _, out var localPath)) continue;
                var bundleFilePath = workspace.BundleManager.ResolvePathToBundleFile(bundle, localPath);
                if (!workspace.ResourceManager.TryGetOrLoadFile(bundleFilePath, out var bundleFile)
                    || !bundleFile.IsInBundle(workspace, bundle)) continue;
                file = bundleFile;
                return true;
            }
        }

        // The game file index contains the streaming package separately from compressed
        // PCK-like files under Sound/. Resolve only the Streaming/Sound copy here.
        var gameCandidates = (workspace.Env.ListFile?.Files ?? Array.Empty<string>())
            .Where(target => IsStreamingWwisePath(target)
                && PathUtils.ParseFileFormat(target).format == KnownFileFormats.SoundPackage
                && HasWwiseResourceStem(Path.GetFileName(target.Replace('\\', '/')), requestedStem, GetWwisePackageExtensionIndex))
            .OrderBy(target => GetWwiseLanguagePriority(Path.GetFileName(target.Replace('\\', '/'))))
            .ThenBy(target => target, StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in gameCandidates) {
            if (workspace.ResourceManager.TryResolveGameFile(candidate, out file)) return true;
        }
        return false;
    }

    private delegate int WwiseExtensionIndex(string filename, out string extension);

    private static bool HasWwiseResourceStem(string filename, string requestedStem, WwiseExtensionIndex extensionIndex)
    {
        var marker = extensionIndex(filename, out var extension);
        return marker >= 0
            && string.Equals(filename[..(marker + extension.Length)], requestedStem, StringComparison.OrdinalIgnoreCase);
    }

    private static int GetWwisePackageExtensionIndex(string filename, out string extension)
    {
        var spckIndex = filename.IndexOf(".spck", StringComparison.OrdinalIgnoreCase);
        var pckIndex = filename.IndexOf(".pck", StringComparison.OrdinalIgnoreCase);
        if (spckIndex >= 0 && (pckIndex < 0 || spckIndex <= pckIndex)) {
            extension = ".spck";
            return spckIndex;
        }
        if (pckIndex >= 0) {
            extension = ".pck";
            return pckIndex;
        }
        extension = string.Empty;
        return -1;
    }

    private static int GetWwiseLanguagePriority(string filename)
    {
        var marker = GetWwisePackageExtensionIndex(filename, out var extension);
        if (marker < 0) marker = GetWwiseBankExtensionIndex(filename, out extension);
        if (marker < 0) return int.MaxValue;
        var suffixStart = marker + extension.Length;
        if (TryGetEnglishBankLanguagePriority(filename, suffixStart, out var englishPriority)) return englishPriority;
        return suffixStart == filename.Length ? 2 : 3;
    }

    private static bool IsStreamingWwisePath(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.StartsWith("streaming/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/streaming/", StringComparison.OrdinalIgnoreCase);
    }

    private static int GetWwiseBankExtensionIndex(string filename, out string extension)
    {
        var sbnkIndex = filename.IndexOf(".sbnk", StringComparison.OrdinalIgnoreCase);
        var bnkIndex = filename.IndexOf(".bnk", StringComparison.OrdinalIgnoreCase);
        if (sbnkIndex >= 0 && (bnkIndex < 0 || sbnkIndex <= bnkIndex)) {
            extension = ".sbnk";
            return sbnkIndex;
        }
        if (bnkIndex >= 0) {
            extension = ".bnk";
            return bnkIndex;
        }
        extension = string.Empty;
        return -1;
    }

    private static bool TryGetEnglishBankLanguagePriority(string filename, int suffixStart, out int priority)
    {
        var suffix = filename[suffixStart..];
        if (suffix.EndsWith(".en", StringComparison.OrdinalIgnoreCase)) {
            priority = 0;
            return true;
        }
        if (System.Text.RegularExpressions.Regex.IsMatch(suffix, @"\.en[-_][a-z0-9]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)) {
            priority = 1;
            return true;
        }
        priority = int.MaxValue;
        return false;
    }

    private static bool PathEquals(string path, string? candidate)
        => !string.IsNullOrWhiteSpace(candidate)
            && string.Equals(path.Replace('\\', '/'), candidate.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static string PreserveAtResourcePathPrefix(string currentPath, string suggestedPath)
    {
        if (currentPath.Length == 0 || currentPath[0] != '@' || suggestedPath.Length == 0 || suggestedPath[0] == '@') return suggestedPath;

        var currentRelative = currentPath[1..].Replace('\\', '/');
        var suggestion = suggestedPath.Replace('\\', '/');
        var currentSlash = currentRelative.LastIndexOf('/');
        var suggestionSlash = suggestion.LastIndexOf('/');
        if (currentSlash > 0 && suggestionSlash > 0
            && currentRelative[..currentSlash].Equals(suggestion[..suggestionSlash], StringComparison.OrdinalIgnoreCase)) {
            // Keep the exact @-prefixed directory spelling while using the suggested filename.
            return "@" + currentRelative[..currentSlash] + suggestion[suggestionSlash..];
        }

        // Some RE games use different @-prefixed resource roots (for example, @_chainsaw/).
        // Carry the marker over for resource suggestions regardless of the game's path prefix.
        return "@" + suggestion;
    }

    private void ApplyPathChange(UIContext context, string newPath, WindowBase? window = null)
    {
        newPath = newPath.NormalizeFilepath();
        if (!Flags.HasFlag(PathPickerFlags.IsPathForIngame)) {
            UndoRedo.RecordSet(context, newPath, window);
            UndoRedo.AttachCallbackToLastAction(UndoRedo.CallbackType.Both, () => context.Filter = context.Get<string>());
            context.Filter = newPath;
            return;
        }

        var workspace = context.GetWorkspace()!;
        if (Path.IsPathRooted(newPath)) {
            newPath = PathUtils.GetTargetFromFullFilepath(newPath) ?? newPath;
        }

        if (Flags.HasFlag(PathPickerFlags.UseTargetPath)) {
            newPath = workspace.Env.GetTargetPath(newPath);
        } else {
            newPath = workspace.Env.GetResourcePath(newPath).ToString();
        }

        UndoRedo.RecordSet(context, newPath, window);
        UndoRedo.AttachCallbackToLastAction(UndoRedo.CallbackType.Both, () => context.Filter = context.Get<string>());
        context.Filter = newPath;
    }

    public delegate bool BundleSaveFileCallback(string savePath, string localPath, string targetPath);
    public delegate void BundleSaveFileCallbackVoid(string savePath, string localPath, string targetPath);

    public static void ShowSaveToBundle(IFileLoader loader, IResourceFile resource, ContentWorkspace workspace, string initialFilename, string? nativePath = null, BundleSaveFileCallbackVoid? callback = null)
    {
        if (!string.IsNullOrEmpty(nativePath) && !Path.IsPathFullyQualified(initialFilename) && !initialFilename.IsNativePath()) nativePath = Path.Combine(Path.GetDirectoryName(nativePath)!, initialFilename).NormalizeFilepath();

        var tempHandle = FileHandle.CreateEmbedded(loader, resource, initialFilename, nativePath);

        ResourcePathPicker.SaveFileToBundle(workspace, tempHandle, (savePath, localPath, nativePath) => {
            var saveSuccess = tempHandle.Save(workspace, savePath);
            callback?.Invoke(savePath, localPath, nativePath);
            return saveSuccess;
        });
    }

    public static void SaveFileToBundle(ContentWorkspace workspace, FileHandle file, BundleSaveFileCallback saveCallback, bool closeFile = true, bool useNewTargetPath = false, string? preserveVirtualPath = null)
    {
        var bundle = workspace.CurrentBundle;
        if (bundle == null) {
            Logger.Error("Can't save file - no active bundle");
            return;
        }

        var fn = file.Filename.ToString();
        var bundleFolder = workspace.BundleManager.GetBundleFolder(bundle);
        var targetFilepath = workspace.Env.RemoveBasePath(file.TargetPath ?? PathUtils.GetTargetFromFullFilepath(file.Filepath) ?? fn).ToString();
        var localFilepath = fn;
        string suggestedSavePath;
        if (AppConfig.Instance.BundleDefaultSaveFullPath) {
            localFilepath = workspace.Env.PrependBasePath(targetFilepath);
            suggestedSavePath = Path.Combine(bundleFolder, localFilepath);
        } else {
            suggestedSavePath = Path.Combine(bundleFolder, localFilepath);
            if (File.Exists(suggestedSavePath)) {
                localFilepath = targetFilepath;
                suggestedSavePath = Path.Combine(bundleFolder, localFilepath);
                Logger.Warn($"The file {suggestedSavePath} already exists, defaulting to the full file path instead.");
            }
        }
        var orgFilename = Path.GetFileName(suggestedSavePath);
        var saveFolder = Path.GetDirectoryName(suggestedSavePath)!;
        if (!Directory.Exists(saveFolder)) {
            Directory.CreateDirectory(saveFolder);
        }
        PlatformUtils.ShowSaveFileDialog((path) => {
            path = path.NormalizeFilepath();
            if (!path.StartsWith(bundleFolder)) {
                Logger.Error("Chosen filepath is not inside the bundle folder! Use Save As instead if it was intentional.");
                return;
            }
            localFilepath = path.Replace(bundleFolder, "").TrimStart('/').ToString();
            var newFilename = Path.GetFileName(path);

            if (File.Exists(path)) {
                Logger.Info($"Target bundle file {path} already exists, replacing it.");
            }

            if (useNewTargetPath) {
                targetFilepath = PathUtils.RemovePlatformPrefix(localFilepath).ToString();
            }

            var customBasePath = AppConfig.Instance.BundleCustomBaseTargetPath.Get()?
                .Replace("{AUTHOR}", bundle.Author)
                .Replace("{BUNDLE_NAME}", bundle.Name)
                .NormalizeFilepath()
                .Trim('/');

            if (!string.IsNullOrEmpty(customBasePath) && (useNewTargetPath || file.TargetPath == null)) {
                targetFilepath = Path.Combine(customBasePath, PathUtils.RemovePlatformPrefix(localFilepath).ToString()).NormalizeFilepath();
            }

            if (bundle.TryFindResourceByLocalPath(localFilepath, out var previousListing) && previousListing.Target != targetFilepath) {
                Logger.Info($"File is already stored in the bundle.json. Re-using existing file's target path.");
                targetFilepath = previousListing.Target;
            }

            // Saving a referenced bank from the path picker's context menu must keep
            // its virtual @ path, even when the physical Bundle target omits it.
            if (!useNewTargetPath && preserveVirtualPath?.StartsWith('@') == true && !targetFilepath.StartsWith('@')) {
                targetFilepath = PreserveAtResourcePathPrefix(preserveVirtualPath, targetFilepath);
            }

            if (!saveCallback.Invoke(path, localFilepath, targetFilepath)) {
                Logger.Error("Failed to save file to bundle in path " + localFilepath);
                return;
            }

            if (useNewTargetPath) {
                workspace.UI.ShowMessage($"Saved as new file to bundle with target path:\n{targetFilepath}\nPath can be modified through the Bundle Manager");
            }

            if (!bundle.ContainsResource(targetFilepath)) {
                bundle.AddResource(localFilepath, targetFilepath, file.Format.format.IsDefaultReplacedBundleResource());
                workspace.Env.ResetListFile();
            }

            bundle.Save();
            if (closeFile && file.References.Count == 0) {
                workspace.ResourceManager.CloseFile(file);
            }
        }, suggestedSavePath);
    }
}

public class ResourceListPathPicker : ListHandlerTyped<string>
{
    private ContentWorkspace? ws;
    private KnownFileFormats[] allowedFormats;

    public ResourceListPathPicker(ContentWorkspace? ws, params KnownFileFormats[] allowedFormats)
    {
        this.ws = ws;
        this.allowedFormats = allowedFormats;
    }

    protected override UIContext CreateElementContext(UIContext context, IList list, int elementIndex)
    {
        var ctx = WindowHandlerFactory.CreateListElementContext(context, elementIndex);
        ctx.uiHandler = new ResourcePathPicker(ws, allowedFormats);
        return ctx;
    }
}
