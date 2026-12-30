using Otomo.Runtime.SessionSecrets;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace Otomo.Server.Observability;

/// <summary>
/// Passes events on with session secret values replaced in the message template and the exception text (spec 30 §6.6):
/// the parts <see cref="SessionSecretEnricher"/> can't change, because a <see cref="LogEvent"/> keeps them read-only. An
/// event without a value is passed on as it is. <c>LoggerSinkConfiguration.Wrap</c> disposes the wrapped sinks.
/// </summary>
public sealed class SessionSecretSink(ILogEventSink inner, ISecretRedactor redactor) : ILogEventSink
{
    private static readonly MessageTemplateParser Parser = new();

    public void Emit(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        inner.Emit(Redacted(logEvent, redactor));
    }

    /// <summary>The event, or a copy with a redacted template and exception.</summary>
    public static LogEvent Redacted(LogEvent logEvent, ISecretRedactor redactor)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        ArgumentNullException.ThrowIfNull(redactor);
        var template = logEvent.MessageTemplate.Text;
        var redactedTemplate = redactor.RedactAll(template);
        var exceptionText = logEvent.Exception?.ToString();
        var redactedException = exceptionText is null ? null : redactor.RedactAll(exceptionText);
        if (ReferenceEquals(template, redactedTemplate) && ReferenceEquals(exceptionText, redactedException))
        {
            return logEvent;
        }
        return new LogEvent(
            logEvent.Timestamp,
            logEvent.Level,
            ReferenceEquals(exceptionText, redactedException) ? logEvent.Exception : new RedactedException(logEvent.Exception!, redactedException!),
            ReferenceEquals(template, redactedTemplate) ? logEvent.MessageTemplate : Parser.Parse(redactedTemplate),
            logEvent.Properties.Select(p => new LogEventProperty(p.Key, p.Value)),
            logEvent.TraceId ?? default,
            logEvent.SpanId ?? default);
    }
}

/// <summary>An exception whose text had a session secret value: it shows only the redacted text.</summary>
public sealed class RedactedException : Exception
{
    private readonly string text;

    public RedactedException(Exception original, string text)
        : base(FirstLine(text))
    {
        ArgumentNullException.ThrowIfNull(original);
        this.text = text;
        HResult = original.HResult;
    }

    public RedactedException()
    {
        text = "";
    }

    public RedactedException(string message)
        : base(message)
    {
        text = message;
    }

    public RedactedException(string message, Exception innerException)
        : base(message, innerException)
    {
        text = message;
    }

    public override string? StackTrace => null;

    public override string ToString() => text;

    private static string FirstLine(string text)
    {
        var end = text.IndexOf('\n', StringComparison.Ordinal);
        return (end < 0 ? text : text[..end]).TrimEnd('\r');
    }
}
