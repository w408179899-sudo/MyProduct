using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private readonly IFreeHuntPointStore? _freeHuntPoints;
    private Action? _updateFreeHuntPointActions;

    private void AttachFreeHuntPointCard(Control section, FlowLayoutPanel modeRow, Control hunterRow,
        params FlowLayoutPanel[] otherRows)
    {
        if (_freeHuntPoints is not { } store) return;
        Control? presetCard = null;
        _mode.SelectedIndexChanged += (_, _) => UpdateCard();
        Shown += async (_, _) =>
        {
            if (_mode.SelectedIndex != (int)HuntMode.Free) return;
            // Let the account window display before laying out the saved-point card.
            await Task.Delay(100);
            UpdateSettingsUi(UpdateCard);
        };

        void UpdateCard()
        {
            if (IsDisposed || Disposing || !Visible) return;
            var show = _mode.SelectedIndex == (int)HuntMode.Free;
            if (show && presetCard is null)
            {
                presetCard = CreateFreeHuntPointCard(store);
                presetCard.Margin = new Padding(10, 0, 0, 0);
                SettingsLayout.AddSideCard(section, modeRow, hunterRow, presetCard, 200);
                DesktopTheme.ApplyChildren(presetCard);
            }
            if (presetCard is null) return;
            modeRow.WrapContents = show;
            foreach (var row in otherRows) row.WrapContents = show;
            presetCard.Visible = show;
            section.PerformLayout();
        }
    }

    private Control CreateFreeHuntPointCard(IFreeHuntPointStore store)
    {
        var choices = new ComboBox
        {
            Name = "freeHuntPresetChoices", DropDownStyle = ComboBoxStyle.DropDownList,
            DisplayMember = nameof(SavedFreeHuntPoint.Name), AccessibleName = UiText.Get("挂机点"), Enabled = false,
            Margin = new Padding(0, 3, 0, 5)
        };
        var name = TextField("freeHuntPresetName");
        name.AccessibleName = name.PlaceholderText = UiText.Get("挂机点名称");
        name.TextAlign = HorizontalAlignment.Center;
        name.MaxLength = AccountScheme.MaximumNameLength;
        name.Width = 116;
        name.Margin = Padding.Empty;
        var save = Button(UiText.Get("保存"), "saveFreeHuntPreset");
        save.AccessibleName = UiText.Get("保存当前点");
        save.AutoSize = false;
        save.Size = save.MinimumSize = new Size(54, SettingsLayout.FieldHeight);
        save.Margin = new Padding(6, 0, 0, 0);
        var card = SettingsLayout.Section(UiText.Get("挂机点"), SettingsLayout.Field(choices), Row(name, save));
        card.Name = "freeHuntPresetCard";
        choices.SelectionChangeCommitted += (_, _) =>
        {
            if (choices.SelectedItem is not SavedFreeHuntPoint point) return;
            ApplyFreeHuntStart(point.ToStart());
            MarkDirty();
        };
        name.TextChanged += (_, _) => UpdateSaveButton();
        _updateFreeHuntPointActions = UpdatePointSelection;
        UpdateSaveButton();
        save.Click += async (_, _) => await EditSettingsAsync(async () =>
        {
            if (_freeStart is not { } start) return;
            var entered = name.Text;
            var (saved, points) = await Task.Run(() => (store.Save(entered, start), store.Load()));
            UpdateSettingsUi(() =>
            {
                SetChoices(points, saved);
                name.Clear();
                _status.Text = UiText.Format("挂机点「{0}」已保存。", saved.Name);
            });
        });
        _ = LoadChoicesAsync();
        return card;

        void UpdateSaveButton() => save.Enabled = choices.Enabled && _freeStart is not null && !string.IsNullOrWhiteSpace(name.Text);

        void UpdatePointSelection()
        {
            if (choices.SelectedItem is SavedFreeHuntPoint selected &&
                (_freeStart is not { } start || selected.MapId != start.MapId ||
                    selected.ToStart().Point != (start.Point with { RecordedAt = null })))
                choices.SelectedIndex = 0;
            UpdateSaveButton();
        }

        void SetChoices(IReadOnlyList<SavedFreeHuntPoint> points, SavedFreeHuntPoint? selected = null)
        {
            choices.Items.Clear();
            choices.Items.Add(UiText.Get("选择挂机点"));
            choices.Items.AddRange(points.Cast<object>().ToArray());
            if (selected is not null) choices.SelectedItem = selected;
            else choices.SelectedIndex = 0;
            choices.Enabled = true;
            UpdateSaveButton();
        }

        async Task LoadChoicesAsync()
        {
            try
            {
                var points = await Task.Run(store.Load);
                UpdateSettingsUi(() => SetChoices(points));
            }
            catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
            {
                UpdateSettingsUi(() => _status.Text = UiText.Get(error.Message));
            }
        }
    }
}
