using Microsoft.Extensions.Options;

namespace Panoptid.Argus.DependencyInjection;

/// <summary>Reports a wrong configuration when the host starts.</summary>
internal sealed class ArgusClientOptionsValidator : IValidateOptions<ArgusClientOptions>
{
    public ValidateOptionsResult Validate(string? name, ArgusClientOptions options)
    {
        try
        {
            options.Validate();
            return ValidateOptionsResult.Success;
        }
        catch (ArgusConfigurationException e)
        {
            return ValidateOptionsResult.Fail("PanoptID Argus: " + e.Message);
        }
    }
}
