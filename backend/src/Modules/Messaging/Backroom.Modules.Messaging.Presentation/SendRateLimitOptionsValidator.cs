using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>Keeps the send limit positive, and at the contract's value or lower in every environment but Development.</summary>
internal sealed class SendRateLimitOptionsValidator(IHostEnvironment environment) : IValidateOptions<SendRateLimitOptions>
{
    public ValidateOptionsResult Validate(string? name, SendRateLimitOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var max = environment.IsDevelopment() ? SendRateLimitOptions.MaxSendsPerWindow : SendRateLimitOptions.ContractSendsPerWindow;
        return options.SendsPerWindow is >= 1 && options.SendsPerWindow <= max
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"{SendRateLimitOptions.SectionName}:SendsPerWindow must be between 1 and {max} in this environment.");
    }
}
