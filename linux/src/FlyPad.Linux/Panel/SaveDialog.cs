// Save / Save As: the GTK file dialog (the portal's, under GNOME), named after the tab. Markdown tabs save as .md (or
// .markdown); the dialog starts in a real file's folder. Mac: PanelRootView.saveAs; Windows: PanelWindow.PickSavePathAsync.
using FlyPad.Core;
using FlyPad.Core.Bridge;
using FlyPad.Linux.Core.Panel;
using FlyPad.Linux.Services;

namespace FlyPad.Linux.Panel;

internal static class SaveDialog
{
    /// <summary>The chosen path, or null when cancelled. The panel stays open while the dialog is (<paramref name="beginBusy"/>).</summary>
    public static async Task<string?> PickAsync(Gtk.Window parent, Document document, EditorTabKind kind, Func<IDisposable> beginBusy)
    {
        using var busy = beginBusy();
        var suggested = SaveNaming.SuggestedFilename(document.Path, document.Title);
        var dialog = Gtk.FileDialog.New();
        dialog.SetTitle(document.Path is null ? "Save" : "Save As");
        dialog.SetInitialName(suggested);
        if (document.Path is { } path && Path.GetDirectoryName(path) is { Length: > 0 } folder && Directory.Exists(folder))
            dialog.SetInitialFolder(Gio.Functions.FileNewForPath(folder));
        if (kind == EditorTabKind.Markdown)
        {
            var markdown = Gtk.FileFilter.New();
            markdown.SetName("Markdown");
            markdown.AddSuffix("md");
            markdown.AddSuffix("markdown");
            var all = Gtk.FileFilter.New();
            all.SetName("All files");
            all.AddPattern("*");
            var filters = Gio.ListStore.New(Gtk.FileFilter.GetGType());
            filters.Append(markdown);
            filters.Append(all);
            dialog.SetFilters(filters);
            dialog.SetDefaultFilter(markdown);
        }
        try
        {
            var file = await dialog.SaveAsync(parent);
            if (file?.GetPath() is not { Length: > 0 } chosen) return null;
            var final = SaveNaming.ForceExtension(chosen, kind);
            // The dialog's own overwrite prompt saw only the typed name: "notes" must not silently replace "notes.md".
            if (SaveNaming.NeedsOverwriteConfirm(chosen, final, File.Exists(final)) && !await ConfirmReplaceAsync(parent, final)) return null;
            return final;
        }
        catch (Exception error)
        {
            // Cancelling raises "Dismissed by user"; anything else is logged by the caller as a failed dialog.
            Log.Event("save dialog closed", ("reason", error.GetType().Name));
            return null;
        }
    }

    private static async Task<bool> ConfirmReplaceAsync(Gtk.Window parent, string path)
    {
        var name = Path.GetFileName(path);
        var dialog = Adw.AlertDialog.New($"\"{name}\" already exists. Do you want to replace it?",
            "Replacing it overwrites its current contents.");
        dialog.AddResponse("cancel", "Cancel");
        dialog.AddResponse("replace", "Replace");
        dialog.SetResponseAppearance("replace", Adw.ResponseAppearance.Destructive);
        dialog.SetDefaultResponse("cancel");
        dialog.SetCloseResponse("cancel");
        var answered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.OnResponse += (_, args) => answered.TrySetResult(args.Response);
        dialog.Present(parent);
        return await answered.Task == "replace";
    }
}
