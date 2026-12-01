namespace SmartCon.Agent.Services.Llm;

public sealed class AgentLlmException : Exception
{
    public AgentLlmException(
        string message,
        int? statusCode = null,
        Exception? innerException = null,
        bool isContextLengthExceeded = false)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        IsContextLengthExceeded = isContextLengthExceeded;
    }

    public int? StatusCode { get; }

    /// <summary>Признак ошибки переполнения контекстного окна провайдера (HTTP 400).</summary>
    public bool IsContextLengthExceeded { get; }
}