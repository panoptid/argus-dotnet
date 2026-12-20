using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Panoptid.Argus.DependencyInjection;

/// <summary>Forwards the log records of the SDK to an <see cref="ILogger"/>.</summary>
internal sealed class LoggerAdapter : IArgusLogger
{
    private readonly ILogger _logger;

    public LoggerAdapter(ILogger logger) => _logger = logger;

    public void Log(ArgusLogLevel level, string message, IReadOnlyList<KeyValuePair<string, object?>> properties)
    {
        var mapped = level switch
        {
            ArgusLogLevel.Debug => LogLevel.Debug,
            ArgusLogLevel.Information => LogLevel.Information,
            ArgusLogLevel.Warning => LogLevel.Warning,
            _ => LogLevel.Error,
        };
        if (_logger.IsEnabled(mapped))
        {
            _logger.Log(mapped, default, new Record(message, properties), null, static (record, _) => record.ToString());
        }
    }

    /// <summary>
    /// The state of a record. Structured loggers read the pairs, all others the text.
    /// </summary>
    private sealed class Record : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private readonly string _message;
        private readonly IReadOnlyList<KeyValuePair<string, object?>> _properties;

        public Record(string message, IReadOnlyList<KeyValuePair<string, object?>> properties)
        {
            _message = message;
            _properties = properties;
        }

        public int Count => _properties.Count + 1;

        public KeyValuePair<string, object?> this[int index] => index == _properties.Count
            ? new KeyValuePair<string, object?>("{OriginalFormat}", _message)
            : _properties[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            for (var i = 0; i < Count; i++)
            {
                yield return this[i];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString()
        {
            var text = new StringBuilder(_message);
            foreach (var property in _properties)
            {
                text.Append(' ').Append(property.Key).Append('=')
                    .Append(Convert.ToString(property.Value, CultureInfo.InvariantCulture));
            }
            return text.ToString();
        }
    }
}
