using FlyPad.Core;
using FlyPad.Linux.Documents;

namespace FlyPad.Linux.Panel;

/// <summary>"Save changes?" for a real file's tab with unsaved changes (macOS: confirmClose in PanelRootView.swift).</summary>
internal static class CloseConfirm
{
    public static async Task<CloseAnswer> AskAsync(Gtk.Widget parent, Document document, Func<IDisposable> beginBusy)
    {
        using var busy = beginBusy();
        try
        {
            var dialog = Adw.AlertDialog.New($"Do you want to save the changes you made to \"{document.Title}\"?",
                "Your changes will be lost if you don't save them.");
            dialog.AddResponse("cancel", "Cancel");
            dialog.AddResponse("discard", "Don't Save");
            dialog.AddResponse("save", "Save");
            dialog.SetResponseAppearance("discard", Adw.ResponseAppearance.Destructive);
            dialog.SetResponseAppearance("save", Adw.ResponseAppearance.Suggested);
            dialog.SetDefaultResponse("save");
            dialog.SetCloseResponse("cancel");
            var answered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.OnResponse += (_, args) => answered.TrySetResult(args.Response);
            dialog.Present(parent);
            return await answered.Task switch
            {
                "save" => CloseAnswer.Save,
                "discard" => CloseAnswer.DontSave,
                _ => CloseAnswer.Cancel,
            };
        }
        catch (Exception error)
        {
            Log.Event("close confirm failed", ("error", error.GetType().Name));
            return CloseAnswer.Cancel;
        }
    }
}
