
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace KnezikCZControlCenter
{
    public partial class MainWindow : Window
    {
        private PerformanceCounter? cpuCounter;
        private PerformanceCounter? ramCounter;
        private DispatcherTimer? updateTimer;

        private ulong totalRamBytes;

        private readonly Queue<double> cpuHistory = new();
        private readonly Queue<double> ramHistory = new();
        private readonly Queue<double> downloadHistory = new();
        private readonly Queue<double> uploadHistory = new();

        private const int HistoryLength = 60;
        private const string CurrentVersion = "1.4";

        private NetworkInterface? activeNetworkAdapter;
        private long previousReceivedBytes;
        private long previousSentBytes;
        private bool networkBaselineSet;

        // SPRÁVCE PROCESŮ
        private bool processUpdateRunning;
        private int processUpdateCounter;

        private readonly Dictionary<int, ProcessCpuSample>
            processCpuHistory = new();

        private const int ProcessUpdateInterval = 3;

        private const string DisabledStartupPath =
            @"Software\KnezikCZ\ControlCenter\DisabledStartup";

        private static readonly HashSet<string> protectedProcesses =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "System", "Registry", "Idle", "csrss",
                "wininit", "services", "lsass", "smss", "winlogon"
            };

        public MainWindow()
        {
            InitializeComponent();

            ProcessDataGrid.EnableRowVirtualization = true;
            ProcessDataGrid.EnableColumnVirtualization = true;

            StartupDataGrid.EnableRowVirtualization = true;
            StartupDataGrid.EnableColumnVirtualization = true;
            StartupDataGrid.SelectionChanged += StartupDataGrid_SelectionChanged;

            LoadComputerInfo();
            LoadDiskInfo();
            LoadNetworkInfo();
            LoadTotalRam();

            InitializeCounters();
            StartMonitoring();

            _ = UpdateProcessesAsync();

            Loaded += MainWindow_Loaded;
            Closed += MainWindow_Closed;
        }

        // NAČTENÍ PO SPUŠTĚNÍ OKNA
        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            await CheckForUpdatesAsync();
            RefreshStartupItems();
        }

        // KONTROLA AKTUALIZACÍ
        private async Task CheckForUpdatesAsync()
        {
            try
            {
                UpdateService updateService = new UpdateService();

                string? latestVersion =
                    await updateService.CheckForUpdateAsync(CurrentVersion);

                if (string.IsNullOrEmpty(latestVersion) || !IsLoaded)
                    return;

                MessageBoxResult result = MessageBox.Show(
                    $"Je dostupná nová verze KnezikCZ Control Center!\n\n" +
                    $"Nainstalovaná verze: {CurrentVersion}\n" +
                    $"Nová verze: {latestVersion}\n\n" +
                    "Chceš otevřít stránku aktualizace?",
                    "Dostupná aktualizace",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);

                if (result == MessageBoxResult.Yes)
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "https://github.com/KnezikCZ/KnezikCZ-Control-Center/releases/latest",
                        UseShellExecute = true
                    });
                }
            }
            catch
            {
                // Kontrola aktualizací nesmí narušit běh aplikace.
            }
        }

        // INFORMACE O PROCESORU
        private void LoadComputerInfo()
        {
            try
            {
                using ManagementObjectSearcher searcher =
                    new ManagementObjectSearcher(
                        "SELECT Name FROM Win32_Processor");

                foreach (ManagementObject processor in searcher.Get())
                {
                    CpuInfo.Text = processor["Name"]?.ToString()
                        ?? "Neznámý procesor";
                    break;
                }
            }
            catch
            {
                CpuInfo.Text = "Informace nejsou dostupné";
            }
        }

        // CELKOVÁ RAM
        private void LoadTotalRam()
        {
            try
            {
                using ManagementObjectSearcher searcher =
                    new ManagementObjectSearcher(
                        "SELECT TotalVisibleMemorySize FROM Win32_OperatingSystem");

                foreach (ManagementObject item in searcher.Get())
                {
                    ulong totalKb = Convert.ToUInt64(
                        item["TotalVisibleMemorySize"]);

                    totalRamBytes = totalKb * 1024;
                    break;
                }
            }
            catch
            {
                totalRamBytes = 0;
            }
        }

        // DISK
        private void LoadDiskInfo()
        {
            try
            {
                DriveInfo? drive = DriveInfo.GetDrives()
                    .FirstOrDefault(d =>
                        d.IsReady &&
                        d.DriveType == DriveType.Fixed);

                if (drive == null)
                {
                    DiskInfo.Text = "Disk nebyl nalezen";
                    DiskDetail.Text = "";
                    return;
                }

                double totalGb = drive.TotalSize / 1024.0 / 1024.0 / 1024.0;
                double freeGb = drive.AvailableFreeSpace / 1024.0 / 1024.0 / 1024.0;
                double usedGb = totalGb - freeGb;

                DiskInfo.Text = $"{drive.Name}  {usedGb:F1} GB využito";
                DiskDetail.Text =
                    $"Volné místo: {freeGb:F1} GB / Celkem: {totalGb:F1} GB";
            }
            catch
            {
                DiskInfo.Text = "Informace o disku nejsou dostupné";
                DiskDetail.Text = "";
            }
        }

        // SÍŤ
        private void LoadNetworkInfo()
        {
            try
            {
                activeNetworkAdapter =
                    NetworkInterface.GetAllNetworkInterfaces()
                    .FirstOrDefault(adapter =>
                        adapter.OperationalStatus == OperationalStatus.Up &&
                        adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                        adapter.NetworkInterfaceType != NetworkInterfaceType.Tunnel &&
                        adapter.GetIPProperties().UnicastAddresses.Any(address =>
                            address.Address.AddressFamily == AddressFamily.InterNetwork));

                if (activeNetworkAdapter == null)
                {
                    NetworkInfo.Text = "Nepřipojeno";
                    NetworkDetail.Text = "Aktivní síť nebyla nalezena";
                    networkBaselineSet = false;
                    return;
                }

                string ipAddress =
                    activeNetworkAdapter.GetIPProperties()
                    .UnicastAddresses
                    .FirstOrDefault(address =>
                        address.Address.AddressFamily == AddressFamily.InterNetwork)?
                    .Address.ToString() ?? "Neznámá IP";

                NetworkInfo.Text = "Připojeno";
                NetworkDetail.Text =
                    $"{activeNetworkAdapter.Name} • {ipAddress}";

                IPv4InterfaceStatistics statistics =
                    activeNetworkAdapter.GetIPv4Statistics();

                previousReceivedBytes = statistics.BytesReceived;
                previousSentBytes = statistics.BytesSent;
                networkBaselineSet = true;
            }
            catch
            {
                activeNetworkAdapter = null;
                networkBaselineSet = false;
                NetworkInfo.Text = "Síť není dostupná";
                NetworkDetail.Text = "Nelze načíst síťový adaptér";
            }
        }

        // ČÍTAČE
        private void InitializeCounters()
        {
            try
            {
                cpuCounter = new PerformanceCounter(
                    "Processor", "% Processor Time", "_Total");

                cpuCounter.NextValue();

                ramCounter = new PerformanceCounter(
                    "Memory", "Available MBytes");

                ramCounter.NextValue();
            }
            catch
            {
                CpuUsage.Text = "Nedostupné";
                RamDetail.Text = "Nedostupné";
            }
        }

        // MONITOROVÁNÍ
        private void StartMonitoring()
        {
            updateTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };

            updateTimer.Tick += UpdateTimer_Tick;
            updateTimer.Start();
        }

        private void UpdateTimer_Tick(object? sender, EventArgs e)
        {
            UpdateCpu();
            UpdateRam();
            UpdateNetwork();

            processUpdateCounter++;

            if (processUpdateCounter >= ProcessUpdateInterval)
            {
                processUpdateCounter = 0;
                _ = UpdateProcessesAsync();
            }
        }

        // CPU
        private void UpdateCpu()
        {
            try
            {
                if (cpuCounter == null)
                    return;

                double usage = Math.Clamp(cpuCounter.NextValue(), 0, 100);
                CpuUsage.Text = $"{usage:F1} %";

                AddHistory(cpuHistory, usage);
                DrawChart(CpuChart, cpuHistory, Brushes.DeepSkyBlue);
            }
            catch
            {
                CpuUsage.Text = "Nedostupné";
            }
        }

        // RAM
        private void UpdateRam()
        {
            try
            {
                if (ramCounter == null || totalRamBytes == 0)
                    return;

                double availableMb = ramCounter.NextValue();
                double totalGb = totalRamBytes / 1024.0 / 1024.0 / 1024.0;
                double availableGb = availableMb / 1024.0;
                double usedGb = Math.Max(0, totalGb - availableGb);

                double usagePercent =
                    totalGb > 0 ? usedGb / totalGb * 100 : 0;

                usagePercent = Math.Clamp(usagePercent, 0, 100);

                RamInfo.Text = $"{usagePercent:F1} % využito";
                RamDetail.Text = $"{usedGb:F1} GB / {totalGb:F1} GB";

                AddHistory(ramHistory, usagePercent);
                DrawChart(RamChart, ramHistory, Brushes.MediumPurple);
            }
            catch
            {
                RamInfo.Text = "Nedostupné";
            }
        }

        // SÍŤOVÝ PROVOZ
        private void UpdateNetwork()
        {
            try
            {
                if (activeNetworkAdapter == null ||
                    activeNetworkAdapter.OperationalStatus != OperationalStatus.Up)
                {
                    LoadNetworkInfo();

                    AddHistory(downloadHistory, 0);
                    AddHistory(uploadHistory, 0);

                    DownloadInfo.Text = "0 MB/s";
                    UploadInfo.Text = "0 MB/s";

                    DrawNetworkChart();
                    return;
                }

                IPv4InterfaceStatistics statistics =
                    activeNetworkAdapter.GetIPv4Statistics();

                long receivedBytes = statistics.BytesReceived;
                long sentBytes = statistics.BytesSent;

                if (!networkBaselineSet)
                {
                    previousReceivedBytes = receivedBytes;
                    previousSentBytes = sentBytes;
                    networkBaselineSet = true;
                }

                double downloadSpeed =
                    Math.Max(0, receivedBytes - previousReceivedBytes)
                    / 1024.0 / 1024.0;

                double uploadSpeed =
                    Math.Max(0, sentBytes - previousSentBytes)
                    / 1024.0 / 1024.0;

                previousReceivedBytes = receivedBytes;
                previousSentBytes = sentBytes;

                DownloadInfo.Text = $"{downloadSpeed:F2} MB/s";
                UploadInfo.Text = $"{uploadSpeed:F2} MB/s";

                AddHistory(downloadHistory, downloadSpeed);
                AddHistory(uploadHistory, uploadSpeed);

                DrawNetworkChart();
            }
            catch
            {
                NetworkInfo.Text = "Síť není dostupná";
                NetworkDetail.Text = "Chyba při měření provozu";
                DownloadInfo.Text = "Nedostupné";
                UploadInfo.Text = "Nedostupné";
            }
        }

        // NAČTENÍ PROCESŮ
        private async Task UpdateProcessesAsync()
        {
            if (processUpdateRunning)
                return;

            processUpdateRunning = true;

            try
            {
                ProcessCountInfo.Text = "Načítám procesy...";

                List<ProcessInfo> results =
                    await Task.Run(() => CollectProcesses());

                if (!IsLoaded)
                    return;

                ProcessDataGrid.ItemsSource = results;
                ProcessCountInfo.Text = $"Spuštěných procesů: {results.Count}";
            }
            catch (Exception ex)
            {
                if (IsLoaded)
                    ProcessCountInfo.Text =
                        "Chyba při načítání procesů: " + ex.Message;
            }
            finally
            {
                processUpdateRunning = false;
            }
        }

        // SBĚR DAT O PROCESECH
        private List<ProcessInfo> CollectProcesses()
        {
            List<ProcessInfo> results = new();
            long currentTimestamp = Stopwatch.GetTimestamp();
            Process[] processes = Process.GetProcesses();

            try
            {
                foreach (Process process in processes)
                {
                    try
                    {
                        process.Refresh();

                        int id = process.Id;
                        string name = process.ProcessName;
                        double memoryMb = process.WorkingSet64 / 1024.0 / 1024.0;
                        TimeSpan cpuTime = process.TotalProcessorTime;
                        double cpuPercent = 0;

                        if (processCpuHistory.TryGetValue(id, out var previous))
                        {
                            double elapsedSeconds =
                                (currentTimestamp - previous.Timestamp) /
                                (double)Stopwatch.Frequency;

                            if (elapsedSeconds > 0)
                            {
                                double cpuSeconds =
                                    (cpuTime - previous.CpuTime).TotalSeconds;

                                cpuPercent = cpuSeconds /
                                    elapsedSeconds /
                                    Environment.ProcessorCount * 100;

                                cpuPercent = Math.Clamp(cpuPercent, 0, 100);
                            }
                        }

                        processCpuHistory[id] = new ProcessCpuSample(
                            cpuTime,
                            currentTimestamp);

                        results.Add(new ProcessInfo
                        {
                            Name = name,
                            Id = id,
                            MemoryMb = memoryMb,
                            CpuPercent = cpuPercent
                        });
                    }
                    catch
                    {
                        // Proces mohl během načítání skončit.
                    }
                }
            }
            finally
            {
                foreach (Process process in processes)
                    process.Dispose();
            }

            HashSet<int> runningIds = results.Select(p => p.Id).ToHashSet();

            foreach (int id in processCpuHistory.Keys.ToList())
            {
                if (!runningIds.Contains(id))
                    processCpuHistory.Remove(id);
            }

            return results.OrderByDescending(p => p.MemoryMb).ToList();
        }

        // OBNOVENÍ PROCESŮ
        private async void RefreshProcessesButton_Click(
            object sender, RoutedEventArgs e)
        {
            await UpdateProcessesAsync();
            processUpdateCounter = 0;
        }

        // UKONČENÍ PROCESU
        private async void EndProcessButton_Click(
            object sender, RoutedEventArgs e)
        {
            if (ProcessDataGrid.SelectedItem is not ProcessInfo selected)
            {
                MessageBox.Show(
                    "Nejdříve vyber proces, který chceš ukončit.",
                    "KnezikCZ Control Center",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            if (selected.Id == Environment.ProcessId ||
                protectedProcesses.Contains(selected.Name))
            {
                MessageBox.Show(
                    "Tento proces je chráněný a nelze ho zde ukončit.",
                    "Chráněný proces",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            MessageBoxResult result = MessageBox.Show(
                $"Opravdu chceš ukončit proces:\n\n" +
                $"{selected.Name}\nID: {selected.Id}\n\n" +
                "Neuložená data mohou být ztracena.",
                "Potvrzení ukončení procesu",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes)
                return;

            EndProcessButton.IsEnabled = false;

            try
            {
                string processName = selected.Name;

                await Task.Run(() =>
                {
                    using Process process = Process.GetProcessById(selected.Id);

                    if (process.Id == Environment.ProcessId)
                        throw new InvalidOperationException(
                            "Nelze ukončit vlastní aplikaci.");

                    process.Kill();
                    process.WaitForExit(2000);
                });

                MessageBox.Show(
                    $"Proces {processName} byl ukončen.",
                    "Proces ukončen",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);

                await UpdateProcessesAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Proces se nepodařilo ukončit.\n\n" + ex.Message,
                    "Chyba",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);

                await UpdateProcessesAsync();
            }
            finally
            {
                EndProcessButton.IsEnabled = true;
            }
        }

        // ==========================================
        // SPRÁVCE AUTOMATICKÉHO SPUŠTĚNÍ
        // ==========================================

        private void RefreshStartupButton_Click(
            object sender, RoutedEventArgs e)
        {
            RefreshStartupItems();
        }

        private void RefreshStartupItems()
        {
            try
            {
                List<StartupInfo> items = new();

                // Položky aktuálního uživatele
                using RegistryKey? userRun =
                    Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Run");

                if (userRun != null)
                {
                    foreach (string valueName in userRun.GetValueNames())
                    {
                        object? value = userRun.GetValue(
                            valueName, null,
                            RegistryValueOptions.DoNotExpandEnvironmentNames);

                        if (value == null)
                            continue;

                        items.Add(new StartupInfo
                        {
                            Name = valueName,
                            Location = value.ToString() ?? "",
                            Status = "Povoleno",
                            RegistryValueName = valueName,
                            IsEnabled = true,
                            IsUserEntry = true
                        });
                    }
                }

                // Zakázané položky aktuálního uživatele
                using RegistryKey? disabledRun =
                    Registry.CurrentUser.OpenSubKey(DisabledStartupPath);

                if (disabledRun != null)
                {
                    foreach (string valueName in disabledRun.GetValueNames())
                    {
                        object? value = disabledRun.GetValue(
                            valueName, null,
                            RegistryValueOptions.DoNotExpandEnvironmentNames);

                        if (value == null)
                            continue;

                        items.Add(new StartupInfo
                        {
                            Name = valueName,
                            Location = value.ToString() ?? "",
                            Status = "Zakázáno",
                            RegistryValueName = valueName,
                            IsEnabled = false,
                            IsUserEntry = true
                        });
                    }
                }

                // Systémové položky – pouze pro zobrazení
                using RegistryKey? systemRun =
                    Registry.LocalMachine.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Run");

                if (systemRun != null)
                {
                    foreach (string valueName in systemRun.GetValueNames())
                    {
                        object? value = systemRun.GetValue(
                            valueName, null,
                            RegistryValueOptions.DoNotExpandEnvironmentNames);

                        if (value == null)
                            continue;

                        items.Add(new StartupInfo
                        {
                            Name = valueName,
                            Location = value.ToString() ?? "",
                            Status = "Systémové",
                            RegistryValueName = valueName,
                            IsEnabled = true,
                            IsUserEntry = false
                        });
                    }
                }

                StartupDataGrid.ItemsSource = items
                    .OrderBy(item => item.Name)
                    .ToList();

                StartupCountInfo.Text =
                    $"Nalezeno položek: {items.Count}";

                UpdateStartupButtons();
            }
            catch (Exception ex)
            {
                StartupCountInfo.Text = "Chyba při načítání";
                MessageBox.Show(
                    "Nepodařilo se načíst automatické spouštění.\n\n" +
                    ex.Message,
                    "Chyba",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void StartupDataGrid_SelectionChanged(
            object sender,
            System.Windows.Controls.SelectionChangedEventArgs e)
        {
            UpdateStartupButtons();
        }

        private void UpdateStartupButtons()
        {
            if (StartupDataGrid == null ||
                EnableStartupButton == null ||
                DisableStartupButton == null)
                return;

            if (StartupDataGrid.SelectedItem is not StartupInfo selected)
            {
                EnableStartupButton.IsEnabled = false;
                DisableStartupButton.IsEnabled = false;
                return;
            }

            EnableStartupButton.IsEnabled =
                selected.IsUserEntry && !selected.IsEnabled;

            DisableStartupButton.IsEnabled =
                selected.IsUserEntry && selected.IsEnabled;
        }

        // ZAKÁZÁNÍ POLOŽKY
        private void DisableStartupButton_Click(
            object sender, RoutedEventArgs e)
        {
            if (StartupDataGrid.SelectedItem is not StartupInfo selected ||
                !selected.IsUserEntry ||
                !selected.IsEnabled)
                return;

            MessageBoxResult result = MessageBox.Show(
                $"Opravdu chceš zakázat automatické spouštění programu:\n\n" +
                $"{selected.Name}\n\n" +
                "Program nebude při příštím přihlášení automaticky spuštěn.",
                "Zakázat automatické spouštění",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes)
                return;

            try
            {
                using RegistryKey? runKey =
                    Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Run",
                        true);

                if (runKey == null)
                    throw new InvalidOperationException(
                        "Nelze otevřít klíč automatického spouštění.");

                object? value = runKey.GetValue(
                    selected.RegistryValueName, null,
                    RegistryValueOptions.DoNotExpandEnvironmentNames);

                if (value == null)
                    throw new InvalidOperationException(
                        "Položka již neexistuje. Obnov seznam.");

                RegistryValueKind kind =
                    runKey.GetValueKind(selected.RegistryValueName);

                using RegistryKey disabledKey =
                    Registry.CurrentUser.CreateSubKey(DisabledStartupPath);

                disabledKey.SetValue(
                    selected.RegistryValueName, value, kind);

                runKey.DeleteValue(selected.RegistryValueName, false);

                RefreshStartupItems();

                MessageBox.Show(
                    "Automatické spouštění bylo zakázáno.",
                    "Hotovo",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Položku se nepodařilo zakázat.\n\n" + ex.Message,
                    "Chyba",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);

                RefreshStartupItems();
            }
        }

        // POVOLENÍ POLOŽKY
        private void EnableStartupButton_Click(
            object sender, RoutedEventArgs e)
        {
            if (StartupDataGrid.SelectedItem is not StartupInfo selected ||
                !selected.IsUserEntry ||
                selected.IsEnabled)
                return;

            MessageBoxResult result = MessageBox.Show(
                $"Opravdu chceš znovu povolit automatické spouštění programu:\n\n" +
                $"{selected.Name}?",
                "Povolit automatické spouštění",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes)
                return;

            try
            {
                using RegistryKey? disabledKey =
                    Registry.CurrentUser.OpenSubKey(DisabledStartupPath, true);

                if (disabledKey == null)
                    throw new InvalidOperationException(
                        "Záloha zakázané položky nebyla nalezena.");

                object? value = disabledKey.GetValue(
                    selected.RegistryValueName, null,
                    RegistryValueOptions.DoNotExpandEnvironmentNames);

                if (value == null)
                    throw new InvalidOperationException(
                        "Zakázaná položka již neexistuje.");

                RegistryValueKind kind =
                    disabledKey.GetValueKind(selected.RegistryValueName);

                using RegistryKey runKey =
                    Registry.CurrentUser.CreateSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Run");

                runKey.SetValue(selected.RegistryValueName, value, kind);
                disabledKey.DeleteValue(selected.RegistryValueName, false);

                RefreshStartupItems();

                MessageBox.Show(
                    "Automatické spouštění bylo znovu povoleno.",
                    "Hotovo",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Položku se nepodařilo povolit.\n\n" + ex.Message,
                    "Chyba",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);

                RefreshStartupItems();
            }
        }

        // HISTORIE
        private static void AddHistory(
            Queue<double> history, double value)
        {
            history.Enqueue(value);

            while (history.Count > HistoryLength)
                history.Dequeue();
        }

        // GRAF CPU A RAM
        private static void DrawChart(
            System.Windows.Controls.Canvas canvas,
            Queue<double> history,
            Brush lineBrush)
        {
            canvas.Children.Clear();

            double width = canvas.ActualWidth;
            double height = canvas.ActualHeight;

            if (width < 10 || height < 10 || history.Count < 2)
                return;

            for (int i = 1; i <= 3; i++)
            {
                double y = height * i / 4;

                canvas.Children.Add(new Line
                {
                    X1 = 0,
                    X2 = width,
                    Y1 = y,
                    Y2 = y,
                    Stroke = new SolidColorBrush(
                        Color.FromArgb(35, 255, 255, 255)),
                    StrokeThickness = 1
                });
            }

            PointCollection points = new();
            double[] values = history.ToArray();

            for (int i = 0; i < values.Length; i++)
            {
                double x = i * width / Math.Max(1, HistoryLength - 1);
                double y = height - values[i] / 100.0 * height;
                points.Add(new Point(x, y));
            }

            canvas.Children.Add(new Polyline
            {
                Points = points,
                Stroke = lineBrush,
                StrokeThickness = 2,
                StrokeLineJoin = PenLineJoin.Round
            });
        }

        // GRAF SÍTĚ
        private void DrawNetworkChart()
        {
            NetworkChart.Children.Clear();

            double width = NetworkChart.ActualWidth;
            double height = NetworkChart.ActualHeight;

            if (width < 10 || height < 10)
                return;

            for (int i = 1; i <= 2; i++)
            {
                double y = height * i / 3;

                NetworkChart.Children.Add(new Line
                {
                    X1 = 0,
                    X2 = width,
                    Y1 = y,
                    Y2 = y,
                    Stroke = new SolidColorBrush(
                        Color.FromArgb(35, 255, 255, 255)),
                    StrokeThickness = 1
                });
            }

            double maxValue = 1;

            if (downloadHistory.Count > 0)
                maxValue = Math.Max(maxValue, downloadHistory.Max());

            if (uploadHistory.Count > 0)
                maxValue = Math.Max(maxValue, uploadHistory.Max());

            maxValue *= 1.2;

            DrawNetworkLine(downloadHistory, Brushes.DeepSkyBlue,
                width, height, maxValue);

            DrawNetworkLine(uploadHistory, Brushes.MediumSeaGreen,
                width, height, maxValue);
        }

        private void DrawNetworkLine(
            Queue<double> history,
            Brush brush,
            double width,
            double height,
            double maxValue)
        {
            if (history.Count < 2)
                return;

            PointCollection points = new();
            double[] values = history.ToArray();

            for (int i = 0; i < values.Length; i++)
            {
                double x = i * width / Math.Max(1, HistoryLength - 1);
                double y = height - values[i] / maxValue * height;
                points.Add(new Point(x, y));
            }

            NetworkChart.Children.Add(new Polyline
            {
                Points = points,
                Stroke = brush,
                StrokeThickness = 2,
                StrokeLineJoin = PenLineJoin.Round
            });
        }

        // UKONČENÍ APLIKACE
        private void MainWindow_Closed(object? sender, EventArgs e)
        {
            updateTimer?.Stop();
            cpuCounter?.Dispose();
            ramCounter?.Dispose();
        }
    }

    // DATA PRO HISTORII VÝKONU PROCESŮ
    public readonly record struct ProcessCpuSample(
        TimeSpan CpuTime,
        long Timestamp);

    // DATA PRO TABULKU PROCESŮ
    public class ProcessInfo
    {
        public string Name { get; set; } = "";
        public int Id { get; set; }
        public double MemoryMb { get; set; }
        public double CpuPercent { get; set; }
    }

    // DATA PRO TABULKU AUTOMATICKÉHO SPUŠTĚNÍ
    public class StartupInfo
    {
        public string Name { get; set; } = "";
        public string Location { get; set; } = "";
        public string Status { get; set; } = "";

        public string RegistryValueName { get; set; } = "";

        public bool IsEnabled { get; set; }
        public bool IsUserEntry { get; set; }
    }
}
