using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace GuardCenter
{
    public partial class MainWindow
    {
        private const int GpuGuardModuleIndex = 10;
        private const int GpuGuardVisibleIncidents = 100;
        private const int GpuGuardRefreshSeconds = 3;
        private const double GpuGuardEventsWindowShare = 0.7;

        private TextBlock gpuGuardAdapterText;
        private TextBlock gpuGuardCommitText;
        private TextBlock gpuGuardProcessText;
        private RichTextBox gpuGuardEventsBox;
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
                double eventsOffset = gpuGuardEventsBox == null ? 0 : gpuGuardEventsBox.VerticalOffset;
                RenderGpuGuardPage();
                if (eventsOffset > 0 && gpuGuardEventsBox != null)
                {
                    // A new text box can only scroll after its first layout.
                    gpuGuardEventsBox.UpdateLayout();
                    gpuGuardEventsBox.ScrollToVerticalOffset(eventsOffset);
                }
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
            gpuGuardEventsBox = null;
            if (incidents.Count == 0)
            {
                AddCard("沒有驅動事件", settings.GpuGuard.Enabled
                    ? "Windows 系統事件記錄裡沒有顯示卡驅動的錯誤或重置。"
                    : "GPU Guard 已關閉，開啟後會讀取系統事件記錄。", null, false);
                return;
            }

            int visible = Math.Min(incidents.Count, GpuGuardVisibleIncidents);
            gpuGuardEventsBox = AddSelectableTextCard(FormatGpuGuardLines(incidents.GetRange(0, visible)));
            // At either end of the list the mouse wheel moves on to the page.
            gpuGuardEventsBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            UpdateGpuGuardEventsHeight();
            if (incidents.Count > visible)
            {
                AddCard(string.Empty, "另有 " + (incidents.Count - visible)
                    + " 次較早的事件，按「複製紀錄」可取得完整清單。", null, false);
            }
        }

        // A long list scrolls inside its card, and the whole card still fits in the window.
        private void UpdateGpuGuardEventsHeight()
        {
            // ViewportHeight still has the old value while the size changes.
            if (gpuGuardEventsBox != null && ContentScrollViewer.ActualHeight > 0)
            {
                gpuGuardEventsBox.MaxHeight = Math.Max(Z(200),
                    ContentScrollViewer.ActualHeight * GpuGuardEventsWindowShare);
            }
        }

        // The page and the copied report use the same lines.
        internal static List<List<KeyValuePair<string, Brush>>> FormatGpuGuardLines(IList<GpuIncident> incidents)
        {
            Brush reset = BrushFromRgb(0xFF, 0x76, 0x76);
            Brush error = BrushFromRgb(0xF2, 0xB8, 0x4B);
            var lines = new List<List<KeyValuePair<string, Brush>>>();
            for (int i = 0; i < incidents.Count; i++)
            {
                GpuIncident incident = incidents[i];
                if (i > 0) AddTextLine(lines, string.Empty, TextBrush);
                AddTextLine(lines, incident.Start.ToString("yyyy-MM-dd HH:mm:ss"), NavIconBrush);
                AddTextPart(lines, incident.IsReset ? "  驅動重置" : "  驅動錯誤", incident.IsReset ? reset : error);
                if (incident.EventCount == 1 && incident.Messages.Count == 1)
                {
                    AddTextPart(lines, "  " + incident.Messages[0], TextBrush);
                }
                else
                {
                    int seconds = (int)Math.Round((incident.End - incident.Start).TotalSeconds);
                    AddTextPart(lines, "  " + incident.EventCount + " 筆事件" + (seconds > 0 ? "，歷時 " + seconds + " 秒" : string.Empty),
                        SubtleBrush);
                    for (int j = 0; j < incident.Messages.Count; j++) AddTextLine(lines, "    " + incident.Messages[j], TextBrush);
                }

                List<KeyValuePair<string, string>> facts = GetGpuGuardFacts(incident.Context);
                for (int j = 0; j < facts.Count; j++)
                {
                    AddTextLine(lines, "    " + facts[j].Key + "  ", SubtleBrush);
                    AddTextPart(lines, facts[j].Value, MutedBrush);
                }
            }
            return lines;
        }

        private static List<KeyValuePair<string, string>> GetGpuGuardFacts(GpuIncidentContext context)
        {
            var facts = new List<KeyValuePair<string, string>>();
            if (context == null) return facts;

            if (context.ForegroundApp.Length > 0)
            {
                facts.Add(new KeyValuePair<string, string>("前景程式", context.ForegroundApp));
            }
            if (context.RecentApps.Count > 0)
            {
                facts.Add(new KeyValuePair<string, string>("稍早使用", string.Join("、", context.RecentApps)));
            }
            var status = new List<string>();
            if (context.VramUsedBytes.HasValue)
            {
                status.Add("VRAM " + GpuGuardModule.FormatBytes(context.VramUsedBytes.Value) + " / "
                    + GpuGuardModule.FormatBytes(context.VramTotalBytes));
            }
            if (context.TemperatureCelsius.HasValue) status.Add(context.TemperatureCelsius.Value + "°C");
            if (context.PowerWatts.HasValue) status.Add(context.PowerWatts.Value.ToString("0") + " W");
            if (context.Commit.LimitBytes > 0) status.Add("虛擬記憶體 " + context.Commit.Percent.ToString("0") + "%");
            if (status.Count > 0)
            {
                facts.Add(new KeyValuePair<string, string>("當時狀態", string.Join(" · ", status)));
            }
            if (context.TopProcesses.Count > 0)
            {
                facts.Add(new KeyValuePair<string, string>("VRAM 用量",
                    GpuGuardModule.FormatProcesses(context.TopProcesses)));
            }
            return facts;
        }

        internal static string FormatGpuGuardReport(IList<GpuIncident> incidents)
        {
            return JoinTextLines(FormatGpuGuardLines(incidents));
        }

        private static void AddTextLine(List<List<KeyValuePair<string, Brush>>> lines, string text, Brush brush)
        {
            lines.Add(new List<KeyValuePair<string, Brush>>());
            AddTextPart(lines, text, brush);
        }

        private static void AddTextPart(List<List<KeyValuePair<string, Brush>>> lines, string text, Brush brush)
        {
            lines[lines.Count - 1].Add(new KeyValuePair<string, Brush>(text, brush));
        }

        private static string JoinTextLines(List<List<KeyValuePair<string, Brush>>> lines)
        {
            var text = new StringBuilder();
            foreach (List<KeyValuePair<string, Brush>> line in lines)
            {
                foreach (KeyValuePair<string, Brush> part in line) text.Append(part.Key);
                text.AppendLine();
            }
            return text.ToString().TrimEnd();
        }

        private RichTextBox AddSelectableTextCard(List<List<KeyValuePair<string, Brush>>> lines)
        {
            RichTextBox box = CreateSelectableText(lines);
            SettingsStack.Children.Add(new Border
            {
                Background = CardBrush,
                BorderBrush = CardBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = ZThickness(18, 14, 18, 14),
                Margin = ZThickness(0, 0, 0, 8),
                Child = box
            });
            return box;
        }

        // Colored text that the user can select and copy like in a document.
        internal RichTextBox CreateSelectableText(List<List<KeyValuePair<string, Brush>>> lines)
        {
            var document = new FlowDocument
            {
                PagePadding = new Thickness(0),
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft JhengHei UI"),
                FontSize = Z(13),
                TextAlignment = TextAlignment.Left
            };
            foreach (List<KeyValuePair<string, Brush>> line in lines)
            {
                // A wrapped line continues further to the right than it starts.
                var paragraph = new Paragraph
                {
                    Margin = ZThickness(48, 0, 0, 3),
                    TextIndent = -Z(48)
                };
                foreach (KeyValuePair<string, Brush> part in line)
                {
                    paragraph.Inlines.Add(new Run(part.Key) { Foreground = part.Value });
                }
                document.Blocks.Add(paragraph);
            }

            var box = new RichTextBox(document)
            {
                Style = null,
                IsReadOnly = true,
                IsUndoEnabled = false,
                AllowDrop = false,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                SelectionBrush = AccentBrush,
                FocusVisualStyle = null,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            // A click must not scroll the page to the start of a long text.
            box.RequestBringIntoView += delegate(object sender, RequestBringIntoViewEventArgs e)
            {
                if (ReferenceEquals(e.TargetObject, box)) e.Handled = true;
            };
            return box;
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
