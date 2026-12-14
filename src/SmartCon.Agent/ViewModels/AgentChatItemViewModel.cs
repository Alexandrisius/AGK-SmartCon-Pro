using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace SmartCon.Agent.ViewModels;

public enum AgentChatItemKind
{
    User = 0,
    Assistant = 1,
    Tool = 2,
    Error = 3,
    Info = 4,
    WorkSummary = 5
}

public sealed partial class AgentChatItemViewModel : ObservableObject
{
    /// <summary>
    /// Максимальный размер скользящего окна размышлений в live-режиме (символы).
    /// Обеспечивает O(1) время вёрстки WPF TextBlock даже при 100 000+ символах chain-of-thought.
    /// </summary>
    public const int LiveReasoningWindowChars = 3000;

    /// <summary>Порог поиска переноса строки в начале окна, чтобы не обрывать первую видимую строку.</summary>
    private const int WindowLineBreakLookahead = 200;

    private readonly StringBuilder _reasoningBuffer = new();
    private bool _syncingReasoningFromBuffer;

    /// <summary>Признак того, что пользователь вручную свернул блок размышлений во время стриминга.</summary>
    public bool IsReasoningCollapsedByUser { get; private set; }

    public AgentChatItemViewModel(AgentChatItemKind kind, string? toolCallId = null)
    {
        Kind = kind;
        ToolCallId = toolCallId;
    }

    public AgentChatItemKind Kind { get; }

    public string KindName => Kind.ToString();

    public string? ToolCallId { get; }

    public string? ToolName { get; init; }

    public IReadOnlyList<AgentAttachmentItemViewModel> Attachments { get; init; } =
        Array.Empty<AgentAttachmentItemViewModel>();

    public bool HasAttachments => Attachments.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHeader))]
    private string _header = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MarkdownText))]
    [NotifyPropertyChangedFor(nameof(HasAnswerText))]
    private string _text = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _isStreaming;

    [ObservableProperty]
    private bool _isSuccess = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetails))]
    private string _details = string.Empty;

    [ObservableProperty]
    private bool _isExpanded;

    /// <summary>
    /// Полный текст размышлений одного сообщения ассистента (используется историей и после завершения стриминга).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReasoning))]
    [NotifyPropertyChangedFor(nameof(ShowReasoningBlock))]
    private string _reasoningText = string.Empty;

    /// <summary>
    /// Текст размышлений для отрисовки в WPF TextBlock: во время стриминга содержит скользящее
    /// окно последних <see cref="LiveReasoningWindowChars"/> символов, а после завершения — полный текст.
    /// </summary>
    [ObservableProperty]
    private string _reasoningDisplayText = string.Empty;

    /// <summary>
    /// The turn's work summary folds the final answer's reasoning into the hidden
    /// work items: false keeps "question + answer" as the visible transcript.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowReasoningBlock))]
    private bool _isReasoningVisible = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReasoningCaption))]
    private string _reasoningHeader = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReasoningCaption))]
    private string _reasoningStatus = string.Empty;

    [ObservableProperty]
    private bool _isReasoningExpanded = true;

    [ObservableProperty]
    private bool _isReasoningStreaming;

    /// <summary>
    /// True for tool cards and intermediate assistant narration of the current
    /// turn. At TurnCompleted every work item except the final answer is hidden
    /// and one WorkSummary row toggles them back.
    /// </summary>
    [ObservableProperty]
    private bool _isWorkItem;

    [ObservableProperty]
    private bool _isVisible = true;

    [ObservableProperty]
    private bool _isWorkExpanded;

    /// <summary>
    /// Items hidden behind this WorkSummary row. The summary command flips their
    /// IsVisible in place, so the transcript order stays intact.
    /// </summary>
    public IReadOnlyList<AgentChatItemViewModel> WorkItems { get; init; } =
        Array.Empty<AgentChatItemViewModel>();

    /// <summary>
    /// Final answer whose reasoning line folds into this work row together with
    /// the hidden steps, so the collapsed transcript is "question + answer" only.
    /// </summary>
    public AgentChatItemViewModel? ReasoningOwner { get; init; }

    public bool HasDetails => !string.IsNullOrEmpty(Details);

    /// <summary>Возвращает <c>true</c>, если накоплен хотя бы один символ размышлений.</summary>
    public bool HasReasoning => _reasoningBuffer.Length > 0 || !string.IsNullOrEmpty(ReasoningText);

    public bool ShowReasoningBlock => HasReasoning && IsReasoningVisible;

    /// <summary>
    /// Добавляет очередной фрагмент размышлений в буфер за O(1) и обновляет скользящее окно
    /// отображения только когда блок размышлений реально раскрыт.
    /// </summary>
    public void AppendReasoningDelta(string delta)
    {
        if (string.IsNullOrEmpty(delta))
            return;

        var wasEmpty = !HasReasoning;
        _reasoningBuffer.Append(delta);

        if (wasEmpty)
        {
            OnPropertyChanged(nameof(HasReasoning));
            OnPropertyChanged(nameof(ShowReasoningBlock));
        }

        if (IsReasoningExpanded)
            ReasoningDisplayText = BuildLiveReasoningWindow(_reasoningBuffer);
    }

    /// <summary>
    /// Завершает стриминг размышлений: переносит полный текст в <see cref="ReasoningText"/>,
    /// освобождает промежуточный <see cref="_reasoningBuffer"/> (без дублирования в памяти)
    /// и сворачивает блок размышлений.
    /// </summary>
    public void FinalizeReasoningStream()
    {
        IsReasoningStreaming = false;
        ReasoningStatus = string.Empty;
        IsReasoningCollapsedByUser = false;

        if (_reasoningBuffer.Length > 0)
        {
            _syncingReasoningFromBuffer = true;
            try
            {
                ReasoningText = _reasoningBuffer.ToString();
            }
            finally
            {
                _syncingReasoningFromBuffer = false;
                _reasoningBuffer.Clear();
                _reasoningBuffer.Capacity = 0;
            }
        }

        if (HasReasoning)
            IsReasoningExpanded = false;
    }

    /// <summary>
    /// Синхронизирует отображаемый текст при прямой записи <see cref="ReasoningText"/>
    /// (например, при загрузке истории чата). Не дублирует исторический текст в <see cref="_reasoningBuffer"/>.
    /// </summary>
    partial void OnReasoningTextChanged(string value)
    {
        if (_syncingReasoningFromBuffer)
            return;

        _reasoningBuffer.Clear();
        if (IsReasoningStreaming && !string.IsNullOrEmpty(value))
            _reasoningBuffer.Append(value);

        ReasoningDisplayText = IsReasoningExpanded
            ? (IsReasoningStreaming ? BuildLiveReasoningWindow(_reasoningBuffer) : value ?? string.Empty)
            : string.Empty;
    }

    /// <summary>
    /// Обновляет <see cref="ReasoningDisplayText"/> при раскрытии блока: во время стриминга
    /// возвращает скользящее окно, после завершения — готовый <see cref="ReasoningText"/> без новых аллокаций.
    /// </summary>
    partial void OnIsReasoningExpandedChanged(bool value)
    {
        if (!value)
            return;

        if (IsReasoningStreaming && _reasoningBuffer.Length > 0)
            ReasoningDisplayText = BuildLiveReasoningWindow(_reasoningBuffer);
        else
            ReasoningDisplayText = _reasoningBuffer.Length > 0 ? _reasoningBuffer.ToString() : ReasoningText;
    }

    /// <summary>
    /// Строит срез последних <see cref="LiveReasoningWindowChars"/> символов из буфера размышлений,
    /// выравнивая границу по переносу строки и не разрывая UTF-16 суррогатные пары (эмодзи).
    /// </summary>
    private static string BuildLiveReasoningWindow(StringBuilder buffer)
    {
        if (buffer.Length <= LiveReasoningWindowChars)
            return buffer.ToString();

        var start = buffer.Length - LiveReasoningWindowChars;
        var scanEnd = Math.Min(buffer.Length, start + WindowLineBreakLookahead);
        var cut = start;
        for (var i = start; i < scanEnd; i++)
        {
            if (buffer[i] == '\n' && i + 1 < buffer.Length)
            {
                cut = i + 1;
                break;
            }
        }

        if (cut < buffer.Length && char.IsLowSurrogate(buffer[cut]))
            cut++;

        return "…\n" + buffer.ToString(cut, buffer.Length - cut);
    }

    /// <summary>
    /// One label, never "Размышления · Размышляю…" side by side: the streaming
    /// status wins while the model thinks, the header settles afterwards.
    /// </summary>
    public string ReasoningCaption =>
        !string.IsNullOrEmpty(ReasoningStatus) ? ReasoningStatus : ReasoningHeader;

    public string MarkdownText => IsStreaming ? string.Empty : Text;

    /// <summary>
    /// False while the model only streams reasoning: the answer bubble stays
    /// hidden until real answer text arrives.
    /// </summary>
    public bool HasAnswerText => !string.IsNullOrEmpty(Text);

    partial void OnIsStreamingChanged(bool value) => OnPropertyChanged(nameof(MarkdownText));

    public bool HasHeader => !string.IsNullOrEmpty(Header);

    public bool HasStatus => !string.IsNullOrEmpty(StatusText);

    public bool IsUser => Kind == AgentChatItemKind.User;

    public bool IsAssistant => Kind == AgentChatItemKind.Assistant;

    public bool IsTool => Kind == AgentChatItemKind.Tool;

    public bool IsError => Kind == AgentChatItemKind.Error;

    public bool IsInfo => Kind == AgentChatItemKind.Info;

    public bool IsWorkSummary => Kind == AgentChatItemKind.WorkSummary;

    public string Alignment => IsUser ? "Right" : "Left";

    [RelayCommand]
    private void ToggleDetails() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private void ToggleReasoning()
    {
        IsReasoningExpanded = !IsReasoningExpanded;
        if (IsReasoningStreaming)
            IsReasoningCollapsedByUser = !IsReasoningExpanded;
    }

    [RelayCommand]
    private void ToggleWork()
    {
        IsWorkExpanded = !IsWorkExpanded;
        foreach (var item in WorkItems)
            item.IsVisible = IsWorkExpanded;
        if (ReasoningOwner is not null)
            ReasoningOwner.IsReasoningVisible = IsWorkExpanded;
    }
}