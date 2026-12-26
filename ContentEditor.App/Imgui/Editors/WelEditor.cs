using ContentPatcher;
using ContentEditor.App.Windowing;
using ReeLib;
using ReeLib.Wel;

namespace ContentEditor.App.ImguiHandling;

public class WelEditor : FileEditor, IWorkspaceContainer, IObjectUIHandler
{
    public override string HandlerName => "Event List";

    public RszInstance? Instance { get; private set; }
    public string Filename => Handle.Filepath;
    public WelFile File => Handle.GetFile<WelFile>();

    public ContentWorkspace Workspace { get; }

    private string eventFilter = "";
    private string eventBrowserStatus = "";
    private int selectedEventIndex = -1;

    protected override bool IsRevertable => context.Changed;

    public WelEditor(ContentWorkspace env, FileHandle file) : base (file)
    {
        Workspace = env;
    }

    protected override void DrawFileContents()
    {
        if (context.children.Count == 0) {
            context.AddChild<WelFile, string>("Bank Path", File, new ResourcePathPicker(context.GetWorkspace(), KnownFileFormats.SoundBank), (f) => f!.BankPath, (f, v) => f.BankPath = v ?? "");
            context.AddChild<WelFile, List<EventInfo>>("Events", File, new ListHandlerTyped<EventInfo>() { Filterable = true }, (f) => f!.Events);
        }

        ImGui.SetNextItemOpen(false, ImGuiCond.FirstUseEver);
        if (ImGui.TreeNode($"TriggerID → Wwise Event ({File.Events.Count} mappings)")) {
            DrawEventBrowser();
            ImGui.TreePop();
        }
        ImGui.Text("Edit bank path and raw event data");
        ImGui.Separator();
        context.ShowChildrenUI();
    }

    private void DrawEventBrowser()
    {
        ImGui.SetNextItemWidth(Math.Min(420 * UI.UIScale, ImGui.GetContentRegionAvail().X));
        if (ImGui.InputTextWithHint("##WelEventFilter", "Search Trigger ID or Event ID", ref eventFilter, 128)) selectedEventIndex = -1;
        ImGui.SameLine();
        if (ImGui.Button("Open linked bank")) OpenLinkedBank(null);

        var rows = Enumerable.Range(0, File.Events.Count)
            .Where(index => string.IsNullOrWhiteSpace(eventFilter)
                || File.Events[index].triggerId.ToString().Contains(eventFilter, StringComparison.OrdinalIgnoreCase)
                || File.Events[index].eventId.ToString().Contains(eventFilter, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var tableHeight = Math.Min(360 * UI.UIScale, Math.Max(140 * UI.UIScale, ImGui.GetContentRegionAvail().Y * 0.55f));
        if (ImGui.BeginTable("WelEventBrowser", 2, ImGuiTableFlags.Resizable | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersInnerV, new System.Numerics.Vector2(0, tableHeight))) {
            ImGui.TableSetupColumn("Game TriggerID", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Wwise Event ID", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableHeadersRow();
            foreach (var index in rows) {
                var item = File.Events[index];
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                if (ImGui.Selectable(item.triggerId.ToString(), selectedEventIndex == index)) selectedEventIndex = index;
                ImGui.TableNextColumn();
                var eventName = WwiseNamesCatalog.GetNameForGame(Workspace.Env.Config.Game, item.eventId);
                var eventLabel = string.IsNullOrWhiteSpace(eventName) ? item.eventId.ToString() : eventName;
                var clickedEvent = ImGui.Selectable(eventLabel + $"##WelEvent{index}", selectedEventIndex == index);
                if (clickedEvent) selectedEventIndex = index;
                if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) {
                    selectedEventIndex = index;
                    OpenLinkedBank(item.eventId, autoPlay: true);
                }
            }
            ImGui.EndTable();
        }

        if (rows.Length == 0) ImGui.TextColored(Colors.Faded, "No trigger or Event ID matches this search.");
        if (selectedEventIndex >= 0 && selectedEventIndex < File.Events.Count) {
            var selected = File.Events[selectedEventIndex];
            ImGui.Text($"Trigger {selected.triggerId} → Event {selected.eventId}");
            ImGui.SameLine();
            if (ImGui.SmallButton("Copy Event ID")) EditorWindow.CurrentWindow?.CopyToClipboard(selected.eventId.ToString(), "Event ID copied!");
            ImGui.SameLine();
            if (ImGui.SmallButton("Find Event in bank")) OpenLinkedBank(selected.eventId);
        }

        if (!string.IsNullOrEmpty(eventBrowserStatus)) ImGui.TextWrapped(eventBrowserStatus);
    }

    private void OpenLinkedBank(uint? eventId, bool autoPlay = false)
    {
        if (string.IsNullOrWhiteSpace(File.BankPath)) {
            eventBrowserStatus = "This WEL file does not contain a bank path.";
            return;
        }
        if (eventId is uint id) {
            if (WwiseAudioFileEditor.TryOpenBankAndSearchEvent(Workspace, File.BankPath, id, out var error, autoPlay)) {
                eventBrowserStatus = $"Opened {File.BankPath} and searched for Event {id}.";
            } else {
                eventBrowserStatus = error ?? "Could not open the linked sound bank.";
            }
            return;
        }
        if (!ResourcePathPicker.TryResolveResourcePath(Workspace, File.BankPath, [KnownFileFormats.SoundBank], out var bank)) {
            eventBrowserStatus = $"Could not resolve linked bank: {File.BankPath}";
            return;
        }
        EditorWindow.CurrentWindow?.AddFileEditor(bank);
        eventBrowserStatus = $"Opened linked bank: {File.BankPath}";
    }

    protected override void OnFileSaved()
    {
        base.OnFileSaved();
        context.ClearChildren();
    }

    void IObjectUIHandler.OnIMGUI(UIContext container)
    {
        this.OnIMGUI();
    }
}

[ObjectImguiHandler(typeof(EventInfo))]
public class WelEventInfoHandler : IObjectUIHandler
{
    public void OnIMGUI(UIContext context)
    {
        if (context.children.Count == 0) {
            WindowHandlerFactory.SetupObjectUIContext(context, typeof(EventInfo), false);
        }

        if (AppImguiHelpers.DuplicatableTreeNode<EventInfo>(context)) {
            context.ShowChildrenUI();
            ImGui.TreePop();
        }
    }
}
