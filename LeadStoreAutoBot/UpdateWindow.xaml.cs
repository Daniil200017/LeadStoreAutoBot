using System;
using System.Threading.Tasks;
using System.Windows;
using LeadStoreAutoBot.Services;

namespace LeadStoreAutoBot;

public partial class UpdateWindow : Window
{
    public UpdateWindow()
    {
        InitializeComponent();
        VersionText.Text = $"Версия {UpdateService.CurrentVersion}";
        Loaded += async (_, __) => await RunAsync();
    }

    private async Task RunAsync()
    {
        try
        {
            // Разбор прошлой попытки обновления. Раньше здесь просто показывалось
            // «Приложение обновлено!» — даже если обновление на самом деле не применилось.
            if (System.IO.File.Exists(Services.AppPaths.UpdateMarkerPath))
            {
                var raw = System.IO.File.ReadAllText(Services.AppPaths.UpdateMarkerPath).Trim();
                try { System.IO.File.Delete(Services.AppPaths.UpdateMarkerPath); } catch { }

                var current = UpdateService.CurrentVersion;
                if (Version.TryParse(raw, out var target) && target > current)
                {
                    // Скачали и подменили exe, а версия не выросла. Значит либо в релиз
                    // выложили сборку со старым <Version>, либо копирование не прошло
                    // (нет прав на папку). В любом случае повторять бессмысленно.
                    UpdateService.Block(target);
                    var nl = Environment.NewLine;
                    MessageBox.Show(
                        $"Обновление до версии {target} не применилось." + nl + nl +
                        $"Установлена по-прежнему {current}. Такое бывает, если в релиз выложили " +
                        "сборку со старым номером версии или у программы нет прав на запись в свою папку." + nl + nl +
                        "Чтобы не качать одно и то же по кругу, автообновление до этой версии отключено. " +
                        "Программа продолжит работать как обычно — сообщи об этом разработчику.",
                        "Обновление не применилось",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else
                {
                    // Всё честно обновилось — заодно снимаем старые блокировки.
                    UpdateService.ClearBlocked();
                    MessageBox.Show($"Приложение обновлено до версии {raw}!", "Обновление",
                                    MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            SetStatus("Проверка обновлений...", true);
            var info = await UpdateService.CheckForUpdateAsync();

            if (info == null)
            {
                LaunchMainAndClose();
                return;
            }

            SetStatus($"Найдено обновление {info.Latest}. Скачивание...", false);
            var progress = new Progress<int>(p =>
            {
                if (p < 0) { Bar.IsIndeterminate = true; }
                else { Bar.IsIndeterminate = false; Bar.Value = p; }
            });

            var newExe = await UpdateService.DownloadAsync(info.DownloadUrl, progress);

            SetStatus("Установка обновления...", true);
            UpdateService.ApplyUpdateAndRestart(newExe, info.Latest);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            try { App.Log.Log("Обновление не удалось: " + ex.Message, LogLevel.Warn); } catch { }
            LaunchMainAndClose();
        }
    }

    private void SetStatus(string text, bool indeterminate)
    {
        StatusText.Text = text;
        Bar.IsIndeterminate = indeterminate;
    }

    private void LaunchMainAndClose()
    {
        var main = new MainWindow();
        Application.Current.MainWindow = main;
        main.Show();
        Close();
    }
}
