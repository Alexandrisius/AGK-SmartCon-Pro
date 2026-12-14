using System.Runtime.CompilerServices;
using Moq;
using SmartCon.Agent.Services;
using SmartCon.Agent.Services.Decisions;
using SmartCon.Agent.Services.Llm;
using SmartCon.Agent.Services.Tools;
using SmartCon.Agent.Services.UI;
using SmartCon.Agent.ViewModels;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Core.Services.Interfaces.Agent;
using SmartCon.Tests.Agent.Support;
using Xunit;

namespace SmartCon.Tests.Agent.ViewModels;

/// <summary>
/// Проверяет, что кнопка Stop (PrimaryActionCommand) остаётся доступной и
/// отменяет активный ход, даже когда отправка была запущена кликом по PrimaryActionCommand (C-01).
/// </summary>
public sealed class AgentMainViewModelStopTests
{
    [Fact]
    public async Task PrimaryActionCommand_WhileBusyFromClick_CanExecuteAndCancelsTurn()
    {
        var store = new InMemoryConversationStore();
        var llm = new BlockingLlmClient();
        var session = new AgentSessionContext();
        var registry = new AgentToolRegistry(Array.Empty<IAgentTool>());
        var settings = new AgentLlmSettings { ApiKey = "sk-test", Model = "test-model" };
        var projectContext = new MutableProjectContextProvider();
        var orchestrator = AgentHarness.Create(llm, registry, store, session, projectContext, settings: settings);
        var dispatcher = new InlineDispatcher();

        using var viewModel = new AgentMainViewModel(
            store,
            orchestrator,
            projectContext,
            llm,
            settings,
            new AgentDecisionsSettings(),
            Mock.Of<IAgentFilePicker>(),
            Mock.Of<IAgentClipboardService>(),
            new AgentConfirmationService(),
            dispatcher,
            session);

        await Task.Delay(30);
        viewModel.SelectedSession = new AgentSessionItemViewModel(
            Guid.NewGuid(),
            "Test",
            DateTime.UtcNow);
        viewModel.InputText = "Проверь виды";

        var turnTask = viewModel.PrimaryActionCommand.ExecuteAsync(null);
        Assert.True(await llm.Started.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // Главное требование C-01: пока идёт ход, запущенный через PrimaryActionCommand,
        // сама PrimaryActionCommand должна оставаться доступной для нажатия "Стоп".
        Assert.True(viewModel.IsBusy);
        Assert.True(viewModel.PrimaryActionCommand.CanExecute(null));

        viewModel.PrimaryActionCommand.Execute(null);
        await turnTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(llm.WasCancelled);
        Assert.False(viewModel.IsBusy);
    }

    private sealed class BlockingLlmClient : IAgentLlmClient
    {
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool WasCancelled { get; private set; }

        public string ProviderName => "test";

        public string Model => "test-model";

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            AgentChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Started.TrySetResult(true);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
            catch (OperationCanceledException)
            {
                WasCancelled = true;
                throw;
            }

            yield break;
        }
    }

    private sealed class InlineDispatcher : IDispatcher
    {
        public bool CheckAccess() => true;

        public void Invoke(Action action) => action();

        public Task InvokeAsync(Action action, CancellationToken ct = default)
        {
            action();
            return Task.CompletedTask;
        }

        /// <summary>В тестовом диспетчере выполняет фоновое обновление сразу синхронно.</summary>
        public void PostBackground(Action action) => action();
    }
}
