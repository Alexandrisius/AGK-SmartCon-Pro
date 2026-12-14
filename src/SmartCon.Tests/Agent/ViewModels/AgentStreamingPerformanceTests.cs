using System.Text;
using SmartCon.Agent.Services;
using SmartCon.Agent.ViewModels;
using SmartCon.Core.Services.Interfaces;
using Xunit;

namespace SmartCon.Tests.Agent.ViewModels;

/// <summary>
/// Проверяет механизмы защиты UI Revit от фриза при длинном стриминге размышлений:
/// скользящее окно отображения <see cref="AgentChatItemViewModel.ReasoningDisplayText"/>,
/// уважение ручного сворачивания блока и фоновую буферизацию в <see cref="AgentStreamProgressRouter"/>.
/// </summary>
public sealed class AgentStreamingPerformanceTests
{
    [Fact]
    public void AppendReasoningDelta_LongStream_CapsLiveDisplayWindowAndPreservesFullTextAfterFinalize()
    {
        var item = new AgentChatItemViewModel(AgentChatItemKind.Assistant)
        {
            IsReasoningStreaming = true,
            IsReasoningExpanded = true
        };

        var expected = new StringBuilder();
        for (var i = 0; i < 400; i++)
        {
            var chunk = $"Строка размышления #{i:000} — проверка производительности окна.\n";
            expected.Append(chunk);
            item.AppendReasoningDelta(chunk);
        }

        Assert.True(expected.Length > 15_000);
        Assert.True(item.HasReasoning);
        // Во время стриминга live-окно строго ограничено (плюс префикс "…\n").
        Assert.True(
            item.ReasoningDisplayText.Length <= AgentChatItemViewModel.LiveReasoningWindowChars + 2,
            $"Ожидалось окно <= {AgentChatItemViewModel.LiveReasoningWindowChars + 2}, получено {item.ReasoningDisplayText.Length}");
        Assert.StartsWith("…\n", item.ReasoningDisplayText, StringComparison.Ordinal);
        Assert.EndsWith("Строка размышления #399 — проверка производительности окна.\n", item.ReasoningDisplayText, StringComparison.Ordinal);

        item.FinalizeReasoningStream();

        Assert.False(item.IsReasoningStreaming);
        Assert.False(item.IsReasoningExpanded);
        Assert.Equal(expected.ToString(), item.ReasoningText);

        // При раскрытии завершённого блока пользователю доступен весь накопленный текст без новых аллокаций.
        item.IsReasoningExpanded = true;
        Assert.Same(item.ReasoningText, item.ReasoningDisplayText);
        Assert.Equal(expected.ToString(), item.ReasoningDisplayText);
    }

    [Fact]
    public void AppendReasoningDelta_WhenCollapsedByUser_DoesNotRebuildDisplayUntilReexpanded()
    {
        var item = new AgentChatItemViewModel(AgentChatItemKind.Assistant)
        {
            IsReasoningStreaming = true,
            IsReasoningExpanded = true
        };

        item.AppendReasoningDelta("Начало размышлений.\n");
        var displayChanges = 0;
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AgentChatItemViewModel.ReasoningDisplayText))
                displayChanges++;
        };

        // Пользователь вручную сворачивает блок во время стриминга.
        item.ToggleReasoningCommand.Execute(null);
        Assert.False(item.IsReasoningExpanded);
        Assert.True(item.IsReasoningCollapsedByUser);

        item.AppendReasoningDelta("Большой скрытый фрагмент 1.\n");
        item.AppendReasoningDelta("Большой скрытый фрагмент 2.\n");

        // Пока блок свёрнут, WPF TextBlock вообще не получает обновлений.
        Assert.Equal(0, displayChanges);
        Assert.False(item.IsReasoningExpanded);

        // После ручного раскрытия пользователь сразу видит свежий хвост.
        item.ToggleReasoningCommand.Execute(null);
        Assert.True(item.IsReasoningExpanded);
        Assert.False(item.IsReasoningCollapsedByUser);
        Assert.Contains("Большой скрытый фрагмент 2.", item.ReasoningDisplayText, StringComparison.Ordinal);
    }

    [Fact]
    public void AgentStreamProgressRouter_CoalescesDeltasOntoBackgroundPriorityAndPreservesEventOrder()
    {
        var dispatcher = new RecordingDispatcher();
        var log = new List<string>();
        var router = new AgentStreamProgressRouter(
            dispatcher,
            (reasoning, text, thinking) =>
            {
                if (!string.IsNullOrEmpty(reasoning))
                    log.Add("reasoning:" + reasoning);
                if (!string.IsNullOrEmpty(text))
                    log.Add("text:" + text);
            },
            ev => log.Add("event:" + ev.Kind),
            flushIntervalMs: 500);

        // 50 дельт подряд с фонового потока: первый запланирует 1 фоновый flush, остальные склеятся в буфер.
        for (var i = 0; i < 50; i++)
            router.Report(AgentProgress.ReasoningDelta("r" + i + ";"));

        Assert.Single(dispatcher.BackgroundPosts);
        Assert.Equal(0, dispatcher.InvokeAsyncCount);

        // До прихода фонового тика приходит управляющее событие ToolStarted — буфер должен сброситься строго ДО него.
        router.Report(new AgentProgress
        {
            Kind = AgentProgressKind.ToolStarted,
            ToolCallId = "call_1",
            ToolName = "list_views"
        });

        Assert.Equal(1, dispatcher.InvokeAsyncCount);
        Assert.Equal(2, log.Count);
        Assert.StartsWith("reasoning:r0;", log[0], StringComparison.Ordinal);
        Assert.EndsWith("r49;", log[0], StringComparison.Ordinal);
        Assert.Equal("event:ToolStarted", log[1]);

        // Отложенный фоновый делегат после уже сброшенного буфера работает вхолостую (без дубликатов).
        dispatcher.DrainBackground();
        Assert.Equal(2, log.Count);

        // После CompleteAndClear новые события и дельты полностью игнорируются (включая ветку CheckAccess=true).
        router.CompleteAndClear();
        dispatcher.AllowDirectAccess = true;
        router.Report(AgentProgress.ReasoningDelta("late"));
        router.Report(new AgentProgress { Kind = AgentProgressKind.ToolStarted, ToolCallId = "call_2", ToolName = "list_views" });
        Assert.Equal(2, log.Count);
    }

    private sealed class RecordingDispatcher : IDispatcher
    {
        public Queue<Action> BackgroundPosts { get; } = new();

        public int InvokeAsyncCount { get; private set; }

        public bool AllowDirectAccess { get; set; }

        public bool CheckAccess() => AllowDirectAccess;

        public void Invoke(Action action) => action();

        public Task InvokeAsync(Action action, CancellationToken ct = default)
        {
            InvokeAsyncCount++;
            action();
            return Task.CompletedTask;
        }

        public void PostBackground(Action action) => BackgroundPosts.Enqueue(action);

        public void DrainBackground()
        {
            while (BackgroundPosts.Count > 0)
                BackgroundPosts.Dequeue().Invoke();
        }
    }
}
