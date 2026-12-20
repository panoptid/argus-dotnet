namespace Panoptid.Argus;

/// <summary>
/// Turns user input into a strict E.164 phone number. Implementations must be safe for concurrent
/// use.
/// </summary>
public interface IPhoneNormalizer
{
    /// <summary>Normalizes a phone number.</summary>
    /// <param name="phoneNumber">The number as typed.</param>
    /// <param name="defaultCountryIso">
    /// The upper-case ISO 3166-1 alpha-2 country of numbers in national format, or
    /// <see langword="null"/> when it is not known.
    /// </param>
    /// <returns>
    /// <c>+</c> followed by 7 to 15 digits, or <see langword="null"/> when that is not possible.
    /// </returns>
    string? Normalize(string phoneNumber, string? defaultCountryIso);
}
