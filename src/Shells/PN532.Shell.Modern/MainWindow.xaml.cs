using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using PN532.Contracts;
using PN532.Core.Cards;
using PN532.Platform;
using PN532.Presentation;

namespace PN532.Shell.Modern;

public partial class MainWindow : Window
{
    private readonly IAppHost _host;
    private readonly WorkbenchViewModel _vm;

    public MainWindow(IAppHost host, string? startupProblem)
    {
        InitializeComponent();
        _host = host;

        var keyStore = new KeyStore();
        _vm = new WorkbenchViewModel(
            host.Workspace,
            host.GetService<IReaderService>(),
            host.GetService<IChameleonService>(),
            host.GetService<IUltraService>(),
            ConfirmDiscard,
            keyStore.Load,
            k => keyStore.MergeAndSave(k),
            KeyStore.LoadCommunityKeys);

        DataContext = _vm;
        if (!string.IsNullOrWhiteSpace(startupProblem))
            Title = $"PN532 工作台 - {startupProblem}";
        Loaded += async (_, _) => await _vm.RefreshPortsAsync();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_host.Workspace.Current is { IsModified: true }
            && MessageBox.Show(this, "当前卡片数据尚未保存，确定退出？", Title, MessageBoxButton.OKCancel,
                MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            e.Cancel = true;

        base.OnClosing(e);
    }

    private bool ConfirmDiscard() => _host.Workspace.Current is not { IsModified: true }
        || MessageBox.Show(this, "当前卡片数据尚未保存，用新数据替换？", Title, MessageBoxButton.OKCancel,
            MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;

    private async void RefreshPorts_Click(object sender, RoutedEventArgs e) => await _vm.RefreshPortsAsync();
    private async void Connect_Click(object sender, RoutedEventArgs e) => await _vm.ConnectAsync();
    private void Disconnect_Click(object sender, RoutedEventArgs e) => _vm.Disconnect();
    private void Cancel_Click(object sender, RoutedEventArgs e) => _vm.Cancel();

    private async void OneClickRead_Click(object sender, RoutedEventArgs e) => await _vm.OneClickCrackReadAsync();
    private async void OneClickWrite_Click(object sender, RoutedEventArgs e) => await _vm.OneClickWriteAsync();

    private async void OneClickWriteUid_Click(object sender, RoutedEventArgs e)
    {
        var input = PromptText("改 UID", "请输入新的 8 位十六进制 UID（如 A1B2C3D4）：", _vm.CardUidText == "—" ? "" : _vm.CardUidText);
        if (input is not null)
            await _vm.OneClickWriteUidAsync(input);
    }

    private async void InspectCard_Click(object sender, RoutedEventArgs e) => await _vm.InspectCardAsync();

    private async void FormatCard_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "格式化将清空卡片数据区并恢复默认密码，确定继续？", Title, MessageBoxButton.OKCancel,
                MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK)
            await _vm.FormatCardAsync();
    }

    private async void RecoverDetection_Click(object sender, RoutedEventArgs e) => await _vm.RecoverDetectionAsync();
    private async void ClearDetection_Click(object sender, RoutedEventArgs e) => await _vm.ClearDetectionAsync();

    private void SwitchToHex_Click(object sender, RoutedEventArgs e) => _vm.IsSimpleView = false;

    private void EditValueBlock_Click(object sender, RoutedEventArgs e)
    {
        var blockStr = PromptText("改值块", "请输入要写入值块的块号（如 4）：", "4");
        if (blockStr is null || !int.TryParse(blockStr, out var block))
            return;
        var valStr = PromptText("改值块", $"请输入块 {block} 的整数值：", "100");
        if (valStr is null || !int.TryParse(valStr, out var val))
            return;
        _vm.Document.SetValueBlock(block, val, 0);
    }

    private void FixBcc_Click(object sender, RoutedEventArgs e) => _vm.Document.FixBlock0Bcc();

    private void CompareFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "卡片文件|*.mct;*.bin;*.mfd;*.dump;*.json|所有文件|*.*" };
        if (dlg.ShowDialog(this) == true)
        {
            _vm.Document.CompareWithFile(dlg.FileName);
            MessageBox.Show(this, string.IsNullOrEmpty(_vm.Document.DiffSummary) ? _vm.Document.Message : _vm.Document.DiffSummary, "双卡对比");
        }
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => _vm.Document.Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => _vm.Document.Redo();

    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard())
            return;
        var dlg = new OpenFileDialog { Filter = "卡片文件|*.mct;*.bin;*.mfd;*.dump;*.eml;*.json|所有文件|*.*" };
        if (dlg.ShowDialog(this) == true)
            _vm.Document.Open(dlg.FileName);
    }

    private void SaveAsFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "MCT (*.mct)|*.mct|BIN (*.bin)|*.bin|JSON (*.json)|*.json" };
        if (dlg.ShowDialog(this) == true)
            _vm.Document.Save(dlg.FileName);
    }

    private async void QuerySlot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int slot })
            await _vm.QuerySlotAsync(slot);
    }

    private async void SaveSlot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int slot })
            await _vm.SaveCurrentToSlotAsync(slot);
    }

    private async void LoadSlot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int slot })
            await _vm.LoadSlotAsync(slot);
    }

    private void SaveToVault_Click(object sender, RoutedEventArgs e)
    {
        var def = _vm.CardUidText != "—" ? $"Card_{_vm.CardUidText}" : $"Card_{DateTime.Now:HHmmss}";
        var name = PromptText("保存至本地卡包", "请输入卡片名称：", def);
        if (name is not null)
            _vm.SaveCurrentToVault(name);
    }

    private void RefreshVault_Click(object sender, RoutedEventArgs e) => _vm.RefreshLocalCards();

    private void LoadVaultItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: LocalCardItem item })
            _vm.LoadLocalCard(item);
    }

    private void LocalCards_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox { SelectedItem: LocalCardItem item })
            _vm.LoadLocalCard(item);
    }

    // ── Expert Tools ──────────────────────────────────────────────────────────

    private async void Baud921600_Click(object sender, RoutedEventArgs e) => await _vm.SetBaudRateAsync(921600);
    private async void DiagnosePrng_Click(object sender, RoutedEventArgs e) => await _vm.DiagnosePrngAsync();
    private async void UnlockFuid_Click(object sender, RoutedEventArgs e) => await _vm.UnlockFuidAsync();
    private async void LockUfuid_Click(object sender, RoutedEventArgs e) => await _vm.LockUfuidAsync();
    private async void LowPower_Click(object sender, RoutedEventArgs e) => await _vm.SetLowPowerAsync();

    private async void VbInc_Click(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(VbBlockBox.Text, out var b) && int.TryParse(VbAmountBox.Text, out var amt))
            await _vm.OperateValueBlockAsync(b, ValueBlockOp.Increment, amt);
    }

    private async void VbDec_Click(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(VbBlockBox.Text, out var b) && int.TryParse(VbAmountBox.Text, out var amt))
            await _vm.OperateValueBlockAsync(b, ValueBlockOp.Decrement, amt);
    }

    private async void NtagInfo_Click(object sender, RoutedEventArgs e) => await _vm.ReadNtagInfoAsync();

    private async void NtagSetPwd_Click(object sender, RoutedEventArgs e) =>
        await _vm.ConfigureNtagPasswordAsync(NtagPwdBox.Text, NtagPackBox.Text, 0x04, readProtect: false);

    private async void Read14443B_Click(object sender, RoutedEventArgs e) => await _vm.ReadIso14443BAsync();
    private async void Read125kId_Click(object sender, RoutedEventArgs e) => await _vm.Read125kIdAsync();
    private async void Write125kId_Click(object sender, RoutedEventArgs e) => await _vm.Write125kIdAsync(LfIdBox.Text);
    private async void Read125kHid_Click(object sender, RoutedEventArgs e) => await _vm.Read125kHidAsync();

    private async void IdentifyChameleon_Click(object sender, RoutedEventArgs e) => await _vm.IdentifyChameleonAsync();
    private async void QueryRssi_Click(object sender, RoutedEventArgs e) => await _vm.QueryRssiAsync();
    private async void SakOn_Click(object sender, RoutedEventArgs e) => await _vm.SetSakModeAsync(true);
    private async void SakOff_Click(object sender, RoutedEventArgs e) => await _vm.SetSakModeAsync(false);
    private async void ResetChameleon_Click(object sender, RoutedEventArgs e) => await _vm.ResetChameleonAsync();
    private async void SendRawAt_Click(object sender, RoutedEventArgs e) => await _vm.SendRawAtAsync(RawAtBox.Text);

    private async void UltraInspect_Click(object sender, RoutedEventArgs e) => await _vm.UltraConnectAndInspectAsync();
    private async void UltraSetNick_Click(object sender, RoutedEventArgs e) => await _vm.UltraSetSlotNicknameAsync(1, UltraNickBox.Text);
    private async void UltraBootloader_Click(object sender, RoutedEventArgs e) => await _vm.UltraEnterBootloaderAsync();

    private string? PromptText(string title, string label, string initial)
    {
        var win = new Window
        {
            Title = title,
            Width = 360,
            Height = 165,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 8) });
        var box = new TextBox { Text = initial, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(box);
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "确定", Width = 75, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "取消", Width = 75, IsCancel = true };
        ok.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        btns.Children.Add(ok);
        btns.Children.Add(cancel);
        panel.Children.Add(btns);
        win.Content = panel;
        box.SelectAll();
        box.Focus();
        return win.ShowDialog() == true ? box.Text : null;
    }
}
