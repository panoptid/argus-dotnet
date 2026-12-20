using System;

namespace Panoptid.Argus;

/// <summary>
/// The configuration of a client is not valid. Its message never quotes a configured value, which
/// could be a credential in the wrong place.
/// </summary>
public sealed class ArgusConfigurationException : ArgumentException
{
    /// <summary>Creates an exception without details.</summary>
    public ArgusConfigurationException()
        : this("The configuration is not valid.")
    {
    }

    /// <summary>Creates an exception with a message.</summary>
    /// <param name="message">What is wrong, without the offending value.</param>
    public ArgusConfigurationException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an exception with a message and a cause.</summary>
    /// <param name="message">What is wrong, without the offending value.</param>
    /// <param name="innerException">The cause.</param>
    public ArgusConfigurationException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
