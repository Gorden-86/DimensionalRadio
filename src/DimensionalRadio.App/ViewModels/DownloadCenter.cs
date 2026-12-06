using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;

namespace DimensionalRadio.App.ViewModels;

/// <summary>一个下载任务。多任务并排时各自一条进度条，不用抢同一行文字。</summary>
public sealed partial class DownloadTask(string title) : ObservableObject
{
    public string Title { get; } = title;

    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _status = "准备中…";
    [ObservableProperty] private bool _failed;

    /// <summary>行尾那一小段文字：平时是百分比，失败就写"失败"。</summary>
    public string TailText => Failed ? "失败" : $"{Progress:P0}";

    partial void OnProgressChanged(double value) => OnPropertyChanged(nameof(TailText));
    partial void OnFailedChanged(bool value) => OnPropertyChanged(nameof(TailText));
}

/// <summary>
/// 全局下载队列。插件安装、更新都从这里走。
///
/// 进度不塞回卡片：卡片高度是固定的，文字一长就把排版顶变形。
/// 浮窗只留最近几条，完成的任务停三秒再自己撤掉。
/// </summary>
public sealed partial class DownloadCenter : ObservableObject
{
    private const int MaxVisible = 3;
    private static readonly TimeSpan LingerTime = TimeSpan.FromSeconds(3);

    public ObservableCollection<DownloadTask> Tasks { get; } = [];

    [ObservableProperty] private bool _hasTasks;

    public DownloadTask Begin(string title)
    {
        var task = new DownloadTask(title);

        Tasks.Add(task);
        Trim();
        HasTasks = Tasks.Count > 0;

        return task;
    }

    public void Finish(DownloadTask task, string status, bool failed = false)
    {
        task.Status = status;
        task.Failed = failed;
        if (!failed) task.Progress = 1;

        _ = Task.Delay(LingerTime).ContinueWith(_ => Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            Tasks.Remove(task);
            HasTasks = Tasks.Count > 0;
        }));
    }

    private void Trim()
    {
        while (Tasks.Count > MaxVisible) Tasks.RemoveAt(0);
    }
}
