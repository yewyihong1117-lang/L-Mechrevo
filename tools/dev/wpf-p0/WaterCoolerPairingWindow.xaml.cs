using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using L_Mechrevo.WpfP0.Services;
using L_Mechrevo.WpfP0.Resources;

namespace L_Mechrevo.WpfP0;

public partial class WaterCoolerPairingWindow : Window
{
    private readonly WaterCoolerRoutingService? _routing;
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private string _lastSignature = "";
    private bool _busy;

    internal WaterCoolerPairingWindow(WaterCoolerRoutingService? routing)
    {
        InitializeComponent();
        _routing = routing;
        Loaded += (_, _) =>
        {
            StartScan();
            RefreshList(force: true);
            _poll.Tick += (_, _) => RefreshList(force: false);
            _poll.Start();
        };
        Closed += (_, _) =>
        {
            _poll.Stop();
            _routing?.StopPairingScan();
        };
    }

    private void StartScan()
    {
        if (_routing == null || !_routing.HasBleBackend)
        {
            BoundStatus.Text = WpfStrings.L("当前后端没有 BLE 水冷接口", "This backend has no BLE water-cooler interface");
            return;
        }
        _routing.ClearDevices();
        _routing.StartPairingScan();
        StatusText.Text = WpfStrings.WcScanning;
        _lastSignature = "";
    }

    private void RefreshList(bool force)
    {
        if (_routing == null)
        {
            return;
        }
        ulong bound = _routing.BoundAddress;
        BoundStatus.Text = bound != 0
            ? WpfStrings.L("已绑定：", "Bound: ") + _routing.BoundDeviceName + $"  ·  MAC {bound:X12}  ·  " + WpfStrings.L("只允许该设备接入", "only this device may connect")
            : WpfStrings.L("尚未绑定：首次连接成功后会自动绑定当前水冷", "Not bound yet; the current cooler is bound automatically after the first connection");
        IReadOnlyList<(string Name, ulong Address, short Rssi)> devices = _routing.DevicesSnapshot();
        List<(string Name, ulong Address, short Rssi)> coolers = devices
            .Where(d => IsCoolerName(d.Name))
            .OrderByDescending(d => d.Address == bound)
            .ThenByDescending(d => d.Rssi)
            .ToList();
        string signature = string.Join("|", coolers.Select(d => d.Address.ToString("X12") + ":" + d.Name + ":" + d.Rssi));
        if (!force && signature == _lastSignature)
        {
            return;
        }
        _lastSignature = signature;
        DeviceList.Children.Clear();
        if (coolers.Count == 0)
        {
            DeviceList.Children.Add(new TextBlock
            {
                Text = WpfStrings.WcNotFound,
                Style = (Style)FindResource("MutedText"),
                Margin = new Thickness(0, 12, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });
            StatusText.Text = WpfStrings.WcScanningShort;
            return;
        }
        foreach ((string name, ulong address, short rssi) in coolers)
        {
            DeviceList.Children.Add(BuildRow(name, address, rssi, address == bound));
        }
        StatusText.Text = WpfStrings.L($"发现水冷设备：{coolers.Count} 台", $"Water coolers found: {coolers.Count}");
    }

    private static bool IsCoolerName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }
        return name.Contains("LCT", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Oasis", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AIO", StringComparison.OrdinalIgnoreCase)
            || name.Contains("水冷", StringComparison.Ordinal);
    }

    private Border BuildRow(string name, ulong address, short rssi, bool bound)
    {
        Border row = new()
        {
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(8),
            Background = bound
                ? new SolidColorBrush(Color.FromArgb(0x33, 0x22, 0xC5, 0x5E))
                : (Brush)FindResource("ControlBrush"),
            BorderBrush = bound
                ? new SolidColorBrush(Color.FromArgb(0x88, 0x22, 0xC5, 0x5E))
                : (Brush)FindResource("CardBorderBrush"),
            BorderThickness = new Thickness(1)
        };
        Grid grid = new();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        StackPanel info = new();
        info.Children.Add(new TextBlock
        {
            Text = name,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold
        });
        info.Children.Add(new TextBlock
        {
            Text = $"MAC {address:X12}   RSSI {rssi} dBm",
            Style = (Style)FindResource("MutedText"),
            Margin = new Thickness(0, 3, 0, 0)
        });
        grid.Children.Add(info);
        Button bind = new()
        {
            Content = bound ? WpfStrings.L("当前锁定", "Locked") : WpfStrings.L("绑定并连接", "Bind & connect"),
            Style = (Style)FindResource("FlatButton"),
            IsEnabled = !bound,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0)
        };
        bind.Click += async (_, _) => await BindAsync(name, address);
        Grid.SetColumn(bind, 1);
        grid.Children.Add(bind);
        row.Child = grid;
        return row;
    }

    private async System.Threading.Tasks.Task BindAsync(string name, ulong address)
    {
        if (_routing == null || _busy)
        {
            return;
        }
        _busy = true;
        try
        {
            StatusText.Text = WpfStrings.WcBindingPrefix + name + "...";
            bool ok = await _routing.BindDeviceAsync(address, name);
            StatusText.Text = ok
                ? WpfStrings.L("已绑定并连接：", "Bound and connected: ") + name
                : WpfStrings.L("绑定失败：请确认设备通电且在附近", "Bind failed: make sure the device is powered on and nearby");
            _lastSignature = "";
            RefreshList(force: true);
        }
        catch (Exception ex)
        {
            StatusText.Text = WpfStrings.WcBindFailed + ex.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e)
    {
        StartScan();
        await System.Threading.Tasks.Task.Delay(300);
        RefreshList(force: true);
    }

    private void Unbind_Click(object sender, RoutedEventArgs e)
    {
        _routing?.UnbindDevice();
        StatusText.Text = WpfStrings.WcUnboundOk;
        _lastSignature = "";
        RefreshList(force: true);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
