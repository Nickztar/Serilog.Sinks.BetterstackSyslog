using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Sinks.Syslog;

namespace Serilog.Sinks.BetterStackSyslog
{
    /// <inheritdoc />
    /// <summary>
    /// Formats messages that comply with syslog RFC5424 & Logtail
    /// https://tools.ietf.org/html/rfc5424
    /// </summary>
    public class BetterstackFormatter : BetterstackFormatterBase
    {
        /// <summary>
        /// Used in place of data that cannot be obtained or is unavailable
        /// </summary>
        private const string NILVALUE = "-";

        private const string DATE_FORMAT = "yyyy'-'MM'-'dd'T'HH':'mm':'ss.ffffffzzz";

        private readonly string applicationName;
        private readonly string messageIdPropertyName;
        private readonly string dataStart;
        private readonly string tokenData;
        private static readonly HashSet<char> KeyEscapeChars = ['=', '"', ']'];
        private static readonly HashSet<char> ValueEscapeChars = ['"', '\\', ']'];

        internal const string DefaultMessageIdPropertyName = "SourceContext";

        /// <summary>
        /// Initialize a new instance of <see cref="BetterstackFormatter"/> class allowing you to specify values for
        /// the facility, application name, template formatter, and message Id property name.
        /// </summary>
        /// <param name="facility"><inheritdoc cref="Facility" path="/summary"/></param>
        /// <param name="applicationName">A user supplied value representing the application name that will appear in the syslog event. Must be all printable ASCII characters. Max length 48. Defaults to the current process name.</param>
        /// <param name="templateFormatter"><inheritdoc cref="BetterstackFormatterBase.templateFormatter" path="/summary"/></param>
        /// <param name="messageIdPropertyName">Where the Id number of the message will be derived from. Defaults to the "SourceContext" property of the syslog event. Property name and value must be all printable ASCII characters with max length of 32.</param>
        /// <param name="sourceHost"><inheritdoc cref="BetterstackFormatterBase.Host" path="/summary"/></param>
        /// <param name="severityMapping"><inheritdoc cref="BetterstackFormatterBase" path="/param[@name='severityMapping']"/></param>
        /// <param name="tokenKey">The key of Logtail token, something like logtail@11111 source_token</param>
        /// <param name="token">Your source token from rsys logtail</param>
        /// <param name="dataName">A name for the structured data, defaults to "Parameters"</param>
        public BetterstackFormatter(
            string tokenKey,
            string token,
            string dataName,
            Facility facility = Facility.Local0, 
            string? applicationName = null,
            ITextFormatter? templateFormatter = null,
            string? messageIdPropertyName = DefaultMessageIdPropertyName,
            string? sourceHost = null,
            Func<LogEventLevel, Severity>? severityMapping = null)
            : base(facility, templateFormatter, sourceHost, severityMapping)
        {
            this.applicationName = applicationName ?? ProcessName;

            // Conform to the RFC
            this.applicationName = new StringCleaner(this.applicationName)
                .WithAsciiPrintable()
                .WithMaxLength(48)
                .Build();

            // Conform to the RFC
            this.messageIdPropertyName = new StringCleaner(messageIdPropertyName ?? DefaultMessageIdPropertyName)
                .WithAsciiPrintable()
                .WithMaxLength(32)
                .Build();

             this.dataStart = $"[{dataName} ";
             this.tokenData = $"[{tokenKey}=\"{token}\"]";
        }

        public override string FormatMessage(LogEvent logEvent)
        {
            var priority = CalculatePriority(logEvent.Level);
            var messageId = GetMessageId(logEvent);

            var timestamp = logEvent.Timestamp.ToString(DATE_FORMAT);
            var sd = RenderStructuredData(logEvent);
            var msg = RenderMessage(logEvent);

            var head = $"<{priority}>1 {timestamp} {Host} {applicationName} {ProcessId} {messageId} ";
            var full = $"{head}{sd} {msg}";
            if (MaxBytes is not { } max || Encoding.UTF8.GetByteCount(full) <= max)
                return full;

            // Too big to send. The properties usually repeat what is in the message, so keep them only while
            // they leave at least half the room for the message; the token always stays.
            var start = Encoding.UTF8.GetByteCount(head) + Encoding.UTF8.GetByteCount(sd) <= max / 2
                ? $"{head}{sd} "
                : $"{head}{tokenData} ";
            var room = max - Encoding.UTF8.GetByteCount(start) - Encoding.UTF8.GetByteCount(TruncatedMarker);
            return start + TruncateUtf8(msg, room) + TruncatedMarker;
        }

        internal const string TruncatedMarker = " [truncated]";

        /// <summary>
        /// Upper bound in UTF-8 bytes for a formatted message, or null for none. Set for UDP, where the OS refuses a
        /// datagram over 65,507 bytes and the event would be lost.
        /// </summary>
        internal int? MaxBytes { get; set; }

        private static string TruncateUtf8(string value, int maxBytes)
        {
            if (maxBytes <= 0)
                return string.Empty;
            // Each char is at least one byte, then shrink until it fits.
            var length = Math.Min(value.Length, maxBytes);
            while (length > 0)
            {
                var over = Encoding.UTF8.GetByteCount(value.Substring(0, length)) - maxBytes;
                if (over <= 0)
                    break;
                length -= Math.Max(1, over / 3);
            }
            // Don't leave half a surrogate pair.
            if (length > 0 && char.IsHighSurrogate(value[length - 1]))
                length--;
            return value.Substring(0, Math.Max(0, length));
        }

        /// <summary>
        /// Get the LogEvent's SourceContext in a format suitable for use as the MSGID field of a syslog message
        /// </summary>
        /// <param name="logEvent">The LogEvent to extract the context from</param>
        /// <returns>The processed SourceContext, or NILVALUE '-' if not set</returns>
        private string GetMessageId(LogEvent logEvent)
        {
            var hasMsgId = logEvent.Properties.TryGetValue(messageIdPropertyName, out var propertyValue);

            if (!hasMsgId || propertyValue == null)
                return NILVALUE;

            var result = new StringCleaner(propertyValue.ToString())
                .WithTrimmed('"')
                .WithUnescapeQuotes()
                .WithAsciiPrintable()
                .WithMaxLength(32)
                .Build();

            // Conform to the RFC's restrictions
            return result is { Length: >= 1 }
                ? result
                : NILVALUE;
        }

        private string RenderStructuredData(LogEvent logEvent)
        {
             var builder = new StringBuilder();
             builder.Append(tokenData);
             if (logEvent.Properties.Count is 0) 
                 return builder.ToString();
                 
             builder.Append(dataStart);
             var propertyLen = logEvent.Properties.Count;
             foreach (var (i, property) in logEvent.Properties.Enumerate())
             {
                 builder
                     .Append(RenderPropertyKey(property.Key))
                     .Append("=\"")
                     .Append(RenderPropertyValue(property.Value))
                     .Append('"');
                 if (i != propertyLen - 1)
                     builder.Append(' ');
             }
             builder.Append(']');
             return builder.ToString();
        }

        private static string RenderPropertyKey(string propertyKey)
        {
            // Conform to the RFC's restrictions
            // Also remove any '=', ']', and '"", as these are also not permitted in structured data parameter names
            // Unescaped regex pattern: [=\"\]]
            return new StringCleaner(propertyKey)
                .WithAsciiPrintable()
                .WithEscapedChars(KeyEscapeChars)
                .WithMaxLength(32)
                .Build();
        }

        /// <summary>
        /// All Serilog property values are quoted, which is unnecessary, as we are going to encase them in
        /// quotes anyway, to conform to the specification for syslog structured data values - so this
        /// removes them and also unescapes any others
        /// </summary>
        private static string RenderPropertyValue(LogEventPropertyValue propertyValue)
        {
            // Trim surrounding quotes, and unescape all others
            // Use a backslash to escape backslashes, double quotes and closing square brackets
            return new StringCleaner(propertyValue.ToString())
                .WithTrimmed('"')
                .WithUnescapeQuotes()
                .WithEscapedChars(ValueEscapeChars)
                .Build();

        }
        
    }
}
