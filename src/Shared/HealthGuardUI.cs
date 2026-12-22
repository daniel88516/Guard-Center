using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GuardCenter
{
    public partial class MainWindow
    {
        private const int HealthGuardModuleIndex = 11;
        private const int HealthGuardVisibleOccurrences = 3;

        private TextBlock healthGuardPortText;

        private void HealthGuardNavButton_Click(object sender, RoutedEventArgs e)
        {
            SelectModule(HealthGuardModuleIndex);
        }

        internal void ShowHealthGuard()
        {
            SelectModule(HealthGuardModuleIndex);
        }

        internal void RefreshHealthGuardUi()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(RefreshHealthGuardUi));
                return;
            }

            RefreshStatus();
            if (selectedModuleIndex == HealthGuardModuleIndex)
            {
                double offset = ContentScrollViewer.VerticalOffset;
                RenderHealthGuardPage();
                ContentScrollViewer.ScrollToVerticalOffset(offset);
            }
        }

        private void RenderHealthGuardPage()
        {
            ConfigureHeader("Health Guard",
                "整理 Windows 寫在系統記錄裡、平常不會跳出來的問題。只等 Windows 通知，不定時掃描。", false);
            SettingsStack.Children.Clear();
            audioDependentCards.Clear();

            HealthGuardSettings health = settings.HealthGuard;
            AddSection("監看", CreateToggle(health.Enabled, delegate(bool value)
            {
                health.Enabled = value;
                controller.ApplyHealthGuardSettings();
            }));
            AddCard("問題通知", "發生當機、磁碟或硬體錯誤時跳出通知，同一種問題 12 小時內只通知一次。",
                CreateToggle(health.NotifyProblems, delegate(bool value)
                {
                    health.NotifyProblems = value;
                    controller.ApplyHealthGuardSettings();
                }), false);

            RenderHealthGuardProblems();

            AddSection("目前狀態");
            healthGuardPortText = CreateGpuGuardValueText();
            AddCard("網路連接埠", "目前用掉的動態連接埠與用量最多的程式。", healthGuardPortText, false);
            RefreshHealthGuardPortsAsync(healthGuardPortText);
            RefreshStatus();
        }

        private void RenderHealthGuardProblems()
        {
            List<HealthProblem> problems = healthGuardModule.GetProblems();
            var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            Button copy = CreateActionButton("複製紀錄", false, delegate
            {
                try
                {
                    Clipboard.SetText(FormatHealthGuardReport(problems));
                    StatusTextBlock.Text = "已複製問題紀錄。";
                }
                catch (Exception ex)
                {
                    StatusTextBlock.Text = "複製失敗：" + ex.Message;
                }
            });
            copy.IsEnabled = problems.Count > 0;
            copy.Margin = ZThickness(0, 0, 8, 0);
            actions.Children.Add(copy);
            Button viewer = CreateActionButton("開啟可靠性監視器", false, delegate
            {
                try
                {
                    using (Process.Start(new ProcessStartInfo("perfmon.exe", "/rel") { UseShellExecute = true }))
                    {
                    }
                }
                catch (Exception ex)
                {
                    StatusTextBlock.Text = "無法開啟可靠性監視器：" + ex.Message;
                }
            });
            viewer.Margin = new Thickness(0);
            actions.Children.Add(viewer);

            AddSection("發現的問題（近 " + (int)HealthGuardModule.HistoryAge.TotalDays + " 天）", actions);
            if (problems.Count == 0)
            {
                AddCard("沒有發現問題", settings.HealthGuard.Enabled
                    ? "系統記錄裡沒有當機、磁碟、硬體或網路連接埠的問題。"
                    : "Health Guard 已關閉，開啟後會讀取系統記錄。", null, false);
                return;
            }
            for (int i = 0; i < problems.Count; i++)
            {
                HealthProblem problem = problems[i];
                AddCard(problem.Rule.Title, FormatHealthGuardProblem(problem, HealthGuardVisibleOccurrences),
                    CreateUacGuardBadge(problem.Occurrences.Count + " 次",
                        GetHealthGuardBrush(problem.Rule.Severity)), false);
            }
        }

        private static Brush GetHealthGuardBrush(HealthSeverity severity)
        {
            return severity == HealthSeverity.Critical ? BrushFromRgb(0xFF, 0x76, 0x76)
                : severity == HealthSeverity.Warning ? BrushFromRgb(0xF2, 0xB8, 0x4B)
                : MutedBrush;
        }

        internal static string FormatHealthGuardProblem(HealthProblem problem, int maximumOccurrences)
        {
            var text = new StringBuilder(problem.Rule.Description);
            for (int i = 0; i < problem.Occurrences.Count && i < maximumOccurrences; i++)
            {
                HealthOccurrence item = problem.Occurrences[i];
                text.AppendLine().Append(item.Time.ToString("yyyy-MM-dd HH:mm:ss"));
                if (item.Detail.Length > 0)
                {
                    text.Append("  ").Append(item.Detail);
                }
            }
            if (problem.Occurrences.Count > maximumOccurrences)
            {
                text.AppendLine().Append("另有 ").Append(problem.Occurrences.Count - maximumOccurrences)
                    .Append(" 次較早的紀錄。");
            }
            return text.ToString();
        }

        internal static string FormatHealthGuardReport(IList<HealthProblem> problems)
        {
            var text = new StringBuilder();
            for (int i = 0; i < problems.Count; i++)
            {
                text.Append(problems[i].Rule.Title).Append("（").Append(problems[i].Occurrences.Count)
                    .AppendLine(" 次）").AppendLine(FormatHealthGuardProblem(problems[i], int.MaxValue))
                    .AppendLine();
            }
            return text.ToString().TrimEnd();
        }

        private async void RefreshHealthGuardPortsAsync(TextBlock target)
        {
            string text;
            try
            {
                PortUsage usage = await Task.Run(new Func<PortUsage>(healthGuardModule.CapturePortUsage));
                var lines = new List<string>
                {
                    "TCP " + usage.TcpUsed + " / " + usage.TcpLimit + " · UDP " + usage.UdpUsed + " / " + usage.UdpLimit
                };
                for (int i = 0; i < usage.Top.Count; i++)
                {
                    lines.Add(usage.Top[i].Name + "  " + usage.Top[i].Ports);
                }
                text = string.Join(Environment.NewLine, lines);
            }
            catch (Exception ex)
            {
                AppLog.WriteRepeating("Health Guard", "ports:" + ex.Message, "Reading port use failed: " + ex);
                text = "無法讀取";
            }
            target.Text = text;
        }
    }
}