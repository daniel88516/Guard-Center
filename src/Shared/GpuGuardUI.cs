using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GuardCenter
{
    public partial class MainWindow
    {
        private const int GpuGuardModuleIndex = 10;
        private const int GpuGuardVisibleIncidents = 15;
        private const int GpuGuardRefreshSeconds = 3;

        private TextBlock gpuGuardAdapterText;
        private TextBlock gpuGuardCommitText;
        private TextBlock gpuGuardProcessText;
        private GpuSnapshot gpuGuardSnapshot;
        private DateTime gpuGuardLastRefresh = DateTime.MinValue;
        private int gpuGuardRefreshInFlight;

        private void GpuGuardNavButton_Click(object sender, RoutedEventArgs e)
        {
            SelectModule(GpuGuardModuleIndex);
        }

        internal void ShowGpuGuard()
        {
            SelectModule(GpuGuardModuleIndex);
        }

        internal void RefreshGpuGuardUi()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(RefreshGpuGuardUi));
                return;
            }

            RefreshStatus();
            if (selectedModuleIndex == GpuGuardModuleIndex)
            {
                double offset = ContentScrollViewer.VerticalOffset;
                RenderGpuGuardPage();
                ContentScrollViewer.ScrollToVerticalOffset(offset);
            }
        }

        private void RenderGpuGuardPage()
        {
            ConfigureHeader("GPU Guard",
                "記錄顯示卡驅動重置與錯誤，並在記憶體快用完時提醒。", false);
            SettingsStack.Children.Clear();
            audioDependentCards.Clear();

            GpuGuardSettings gpu = settings.GpuGuard;
            AddSection("監看", CreateToggle(gpu.Enabled, delegate(bool value)
            {
                gpu.Enabled = value;
                controller.ApplyGpuGuardSettings();
            }));
            AddCard("驅動事件通知", "驅動重置或回報錯誤時跳出通知，同一次事故只通知一次。",
                CreateToggle(gpu.NotifyDriverEvents, delegate(bool value)
                {
                    gpu.NotifyDriverEvents = value;
                    controller.ApplyGpuGuardSettings();
                }), false);
            AddCard("虛擬記憶體警告",
                "認可用量達到上限的 " + gpu.CommitWarningPercent + "% 時提醒，再滿下去程式會開始當掉。",
                CreateToggle(gpu.WarnHighCommit, delegate(bool value)
                {
                    gpu.WarnHighCommit = value;
                    controller.ApplyGpuGuardSettings();
                }), false);
            AddCard("顯示卡記憶體警告",
                "VRAM 用量達到 " + gpu.VramWarningPercent + "% 時提醒。遊戲和訓練常會刻意用滿，預設關閉。",
                CreateToggle(gpu.WarnHighVram, delegate(bool value)
                {
                    gpu.WarnHighVram = value;
                    controller.ApplyGpuGuardSettings();
                }), false);

            AddSection("目前狀態");
            gpuGuardAdapterText = CreateGpuGuardValueText();
            gpuGuardCommitText = CreateGpuGuardValueText();
            gpuGuardProcessText = CreateGpuGuardValueText();
            AddCard("顯示卡", "專用記憶體、溫度、功耗與使用率。", gpuGuardAdapterText, false);
            AddCard("虛擬記憶體", "整台電腦的認可用量與上限（實體記憶體加分頁檔）。", gpuGuardCommitText, false);
            AddCard("VRAM 用量最高的程式", "依目前佔用的顯示卡記憶體排序。", gpuGuardProcessText, false);
            ApplyGpuGuardSnapshot();
            RefreshGpuGuardSnapshotAsync();

            RenderGpuGuardIncidents();
            RefreshStatus();
        }

        private void RenderGpuGuardIncidents()
        {
            List<GpuIncident> incidents = gpuGuardModule.GetIncidents();
            var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            Button copy = CreateActionButton("複製紀錄", false, delegate
            {
                try
                {
                    Clipboard.SetText(FormatGpuGuardReport(incidents));
                    StatusTextBlock.Text = "已複製驅動事件紀錄。";
                }
                catch (Exception ex)
                {
                    StatusTextBlock.Text = "複製失敗：" + ex.Message;
                }
            });
            copy.IsEnabled = incidents.Count > 0;
            copy.Margin = ZThickness(0, 0, 8, 0);
            actions.Children.Add(copy);
            Button viewer = CreateActionButton("開啟事件檢視器", false, delegate
            {
                try
                {
                    using (Process.Start(new ProcessStartInfo("eventvwr.msc") { UseShellExecute = true }))
                    {
                    }
                }
                catch (Exception ex)
                {
                    StatusTextBlock.Text = "無法開啟事件檢視器：" + ex.Message;
                }
            });
            viewer.Margin = new Thickness(0);
            actions.Children.Add(viewer);

            AddSection("驅動事件（近 " + (int)GpuGuardModule.HistoryAge.TotalDays + " 天）", actions);
            if (incidents.Count == 0)
            {
                AddCard("沒有驅動事件", settings.GpuGuard.Enabled
                    ? "Windows 系統事件記錄裡沒有顯示卡驅動的錯誤或重置。"
                    : "GPU Guard 已關閉，開啟後會讀取系統事件記錄。", null, false);
                return;
            }

            Brush warning = BrushFromRgb(0xF2, 0xB8, 0x4B);
            Brush bad = BrushFromRgb(0xFF, 0x76, 0x76);
            int visible = Math.Min(incidents.Count, GpuGuardVisibleIncidents);
            for (int i = 0; i < visible; i++)
            {
                AddCard(incidents[i].Start.ToString("yyyy-MM-dd HH:mm:ss"),
                    FormatGpuGuardIncident(incidents[i]),
                    CreateUacGuardBadge(incidents[i].IsReset ? "驅動重置" : "驅動錯誤",
                        incidents[i].IsReset ? bad : warning), false);
            }
            if (incidents.Count > visible)
            {
                AddCard(string.Empty, "另有 " + (incidents.Count - visible)
                    + " 次較早的事件，按「複製紀錄」可取得完整清單。", null, false);
            }
        }

        internal static string FormatGpuGuardIncident(GpuIncident incident)
        {
            var text = new StringBuilder();
            int seconds = (int)Math.Round((incident.End - incident.Start).TotalSeconds);
            text.Append(incident.EventCount).Append(" 筆事件");
            if (seconds > 0)
            {
                text.Append("，歷時 ").Append(seconds).Append(" 秒");
            }
            text.AppendLine().Append(string.Join(Environment.NewLine, incident.Messages));

            GpuIncidentContext context = incident.Context;
            if (context == null)
            {
                return text.ToString();
            }

            var facts = new List<string>();
            if (context.ForegroundApp.Length > 0) facts.Add("前景程式 " + context.ForegroundApp);
            if (context.RecentApps.Count > 0) facts.Add("稍早使用 " + string.Join("、", context.RecentApps));
            if (context.VramUsedBytes.HasValue)
            {
                facts.Add("VRAM " + GpuGuardModule.FormatBytes(context.VramUsedBytes.Value) + " / "
                    + GpuGuardModule.FormatBytes(context.VramTotalBytes));
            }
            if (context.TemperatureCelsius.HasValue) facts.Add(context.TemperatureCelsius.Value + "°C");
            if (context.PowerWatts.HasValue) facts.Add(context.PowerWatts.Value.ToString("0") + " W");
            if (context.Commit.LimitBytes > 0)
            {
                facts.Add("虛擬記憶體 " + context.Commit.Percent.ToString("0") + "%");
            }
            text.AppendLine().Append("當時：").Append(string.Join("，", facts));
            if (context.TopProcesses.Count > 0)
            {
                text.AppendLine().Append("VRAM 用量：")
                    .Append(GpuGuardModule.FormatProcesses(context.TopProcesses));
            }
            return text.ToString();
        }

        internal static string FormatGpuGuardReport(IList<GpuIncident> incidents)
        {
            var text = new StringBuilder();
            for (int i = 0; i < incidents.Count; i++)
            {
                text.Append(incidents[i].Start.ToString("yyyy-MM-dd HH:mm:ss")).Append("  ")
                    .AppendLine(incidents[i].IsReset ? "驅動重置" : "驅動錯誤")
                    .AppendLine(FormatGpuGuardIncident(incidents[i])).AppendLine();
            }
            return text.ToString().TrimEnd();
        }

        private TextBlock CreateGpuGuardValueText()
        {
            return new TextBlock
            {
                Text = "讀取中…",
                FontSize = Z(13.5),
                Foreground = TextBrush,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = Z(380)
            };
        }

        // Called by the one-second timer that runs only while the window is in the foreground.
        private void PollGpuGuardSnapshot()
        {
            if (selectedModuleIndex == GpuGuardModuleIndex
                && (DateTime.UtcNow - gpuGuardLastRefresh).TotalSeconds >= GpuGuardRefreshSeconds)
            {
                RefreshGpuGuardSnapshotAsync();
            }
        }

        private async void RefreshGpuGuardSnapshotAsync()
        {
            if (Interlocked.Exchange(ref gpuGuardRefreshInFlight, 1) != 0)
            {
                return;
            }

            try
            {
                gpuGuardSnapshot = await Task.Run(new Func<GpuSnapshot>(gpuGuardModule.CaptureSnapshot));
                gpuGuardLastRefresh = DateTime.UtcNow;
                if (!audioRefreshClosed && selectedModuleIndex == GpuGuardModuleIndex)
                {
                    ApplyGpuGuardSnapshot();
                }
            }
            catch (Exception ex)
            {
                gpuGuardLastRefresh = DateTime.UtcNow;
                AppLog.WriteRepeating("GPU Guard", "snapshot:" + ex.Message, "Reading GPU status failed: " + ex);
            }
            finally
            {
                Interlocked.Exchange(ref gpuGuardRefreshInFlight, 0);
            }
        }

        private void ApplyGpuGuardSnapshot()
        {
            GpuSnapshot snapshot = gpuGuardSnapshot;
            if (snapshot == null || gpuGuardAdapterText == null)
            {
                return;
            }

            if (!snapshot.AdapterFound)
            {
                gpuGuardAdapterText.Text = "找不到硬體顯示卡";
            }
            else
            {
                var facts = new List<string>();
                facts.Add(snapshot.VramUsedBytes.HasValue
                    ? "VRAM " + GpuGuardModule.FormatBytes(snapshot.VramUsedBytes.Value) + " / "
                        + GpuGuardModule.FormatBytes(snapshot.VramTotalBytes)
                    : "VRAM " + GpuGuardModule.FormatBytes(snapshot.VramTotalBytes));
                if (snapshot.TemperatureCelsius.HasValue) facts.Add(snapshot.TemperatureCelsius.Value + "°C");
                if (snapshot.PowerWatts.HasValue) facts.Add(snapshot.PowerWatts.Value.ToString("0") + " W");
                if (snapshot.UtilizationPercent.HasValue) facts.Add(snapshot.UtilizationPercent.Value + "%");
                gpuGuardAdapterText.Text = snapshot.AdapterName
                    + (snapshot.DriverVersion.Length > 0 ? "（驅動 " + snapshot.DriverVersion + "）" : string.Empty)
                    + Environment.NewLine + string.Join(" · ", facts);
            }

            gpuGuardCommitText.Text = snapshot.Commit.LimitBytes <= 0
                ? "無法讀取"
                : GpuGuardModule.FormatBytes(snapshot.Commit.UsedBytes) + " / "
                    + GpuGuardModule.FormatBytes(snapshot.Commit.LimitBytes) + "（"
                    + snapshot.Commit.Percent.ToString("0") + "%）";

            var lines = new List<string>();
            for (int i = 0; i < snapshot.TopProcesses.Count; i++)
            {
                lines.Add(snapshot.TopProcesses[i].Name + "  "
                    + GpuGuardModule.FormatBytes(snapshot.TopProcesses[i].Bytes));
            }
            gpuGuardProcessText.Text = lines.Count == 0 ? "無資料" : string.Join(Environment.NewLine, lines);
        }
    }
}
