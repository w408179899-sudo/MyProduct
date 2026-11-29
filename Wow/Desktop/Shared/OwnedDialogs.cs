namespace Wow.Desktop.Shared;

internal static class OwnedDialogs
{
    internal static DialogResult Show(Form dialog, IWin32Window owner)
    {
        if (owner is not Form parent) return dialog.ShowDialog(owner);
        parent.AddOwnedForm(dialog);
        try { return dialog.ShowDialog(owner); }
        finally { parent.RemoveOwnedForm(dialog); }
    }

    internal static void CloseDescendants(Form parent)
    {
        foreach (var child in parent.OwnedForms)
        {
            CloseDescendants(child);
            if (!child.IsDisposed) child.Close();
        }
    }
}
