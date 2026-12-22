namespace Panoptid.Argus;

/// <summary>
/// The names the API uses for enum values. A value that is not defined, such as a number cast to an
/// enum, has no name.
/// </summary>
internal static class WireNames
{
    public static string? Of(EvaluateEventType value) => value switch
    {
        EvaluateEventType.OtpSend => "otp.send",
        EvaluateEventType.LoginAttempt => "auth.login_attempt",
        _ => null,
    };

    public static string? Of(OutcomeType value) => value switch
    {
        OutcomeType.OtpVerify => "otp.verify",
        OutcomeType.OtpSendFailed => "otp.send_failed",
        OutcomeType.LoginSucceeded => "auth.login_succeeded",
        OutcomeType.LoginFailed => "auth.login_failed",
        OutcomeType.FraudConfirmed => "feedback.fraud_confirmed",
        OutcomeType.FalsePositive => "feedback.false_positive",
        _ => null,
    };

    public static string? Of(ArgusChannel? value) => value switch
    {
        ArgusChannel.Sms => "sms",
        ArgusChannel.WhatsApp => "whatsapp",
        ArgusChannel.Voice => "voice",
        ArgusChannel.Email => "email",
#pragma warning disable CS0618 // Keep v1.x wire mapping for deprecated surface channels.
        ArgusChannel.Web => "web",
        ArgusChannel.Mobile => "mobile",
#pragma warning restore CS0618
        ArgusChannel.Telegram => "telegram",
        ArgusChannel.Viber => "viber",
        ArgusChannel.FlashCall => "flashcall",
        ArgusChannel.Push => "push",
        ArgusChannel.Rcs => "rcs",
        ArgusChannel.Line => "line",
        ArgusChannel.Zalo => "zalo",
        ArgusChannel.WeChat => "wechat",
        ArgusChannel.KakaoTalk => "kakaotalk",
        _ => null,
    };

    /// <summary>
    /// Normalizes and validates a custom delivery channel slug against <c>^[a-z][a-z0-9_-]{1,31}$</c>.
    /// Returns <see langword="null"/> when empty or invalid.
    /// </summary>
    public static string? ParseChannelSlug(string? raw)
    {
        if (raw is null)
        {
            return null;
        }
        var slug = Ascii.ToLower(raw.Trim());
        if (slug.Length is < 2 or > 32 || slug[0] is < 'a' or > 'z')
        {
            return null;
        }
        for (var i = 1; i < slug.Length; i++)
        {
            if (slug[i] is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-'))
            {
                return null;
            }
        }
        return slug;
    }

    public static string? Of(AttestationStatus value) => value switch
    {
        AttestationStatus.None => "none",
        AttestationStatus.Pass => "pass",
        AttestationStatus.Fail => "fail",
        _ => null,
    };

    public static string? Of(AttestationProvider? value) => value switch
    {
        AttestationProvider.AppAttest => "app_attest",
        AttestationProvider.PlayIntegrity => "play_integrity",
        AttestationProvider.FirebaseAppCheck => "firebase_app_check",
        AttestationProvider.Custom => "custom",
        _ => null,
    };

    public static string? Of(ArgusVerdict value) => value switch
    {
        ArgusVerdict.Allow => "allow",
        ArgusVerdict.Challenge => "challenge",
        ArgusVerdict.Block => "block",
        _ => null,
    };

    public static ArgusVerdict? ParseVerdict(string? name) => name switch
    {
        "allow" => ArgusVerdict.Allow,
        "challenge" => ArgusVerdict.Challenge,
        "block" => ArgusVerdict.Block,
        _ => null,
    };
}
