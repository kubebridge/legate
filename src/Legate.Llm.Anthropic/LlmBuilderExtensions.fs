// SPDX-License-Identifier: Apache-2.0
namespace Legate.Llm

open System
open System.Runtime.CompilerServices
open Microsoft.Extensions.Configuration

// Registration over LegateBuilder.Llm: AddAnthropic binds the
// Legate:Llm:Providers:Anthropic section over the native defaults (model,
// timeout, thinking mode, output cap), applies the optional configure
// callback, validates, and registers one provider instance. The overloads
// without a configuration read the section when the host starts; the ones
// with it read it during the call. SDK retries stay disabled and only the
// configured network timeout applies.

/// Binds the <c>Legate:Llm:Providers:Anthropic</c> section over the native
/// defaults and registers the provider. Internal.
module internal AnthropicRegistration =

    /// Binds the section over the defaults, applies the callback, validates,
    /// and builds the provider.
    /// <param name="configure">Adjusts the bound options, or null to keep them.</param>
    /// <param name="section">The provider's settings section.</param>
    let private build
        (configure: Action<AnthropicLlmOptions> | null)
        (section: IConfigurationSection)
        : Legate.ILlmProvider =
        let options = AnthropicLlmOptions()
        section.Bind(options)

        match configure with
        | null -> ()
        | callback -> callback.Invoke(options)

        match options.Validate() with
        | null -> ()
        | violation ->
            raise (InvalidOperationException($"Invalid {AnthropicLlmOptions.ConfigurationSectionPath}: %s{violation}"))

        AnthropicProvider(options)

    /// Registers the provider with the settings Legate itself uses, read
    /// when the host starts.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configure">Adjusts the bound options, or null to keep them.</param>
    let addAnthropic (builder: Legate.LlmBuilder, configure: Action<AnthropicLlmOptions> | null) : unit =
        ArgumentNullException.ThrowIfNull(builder)
        builder.AddProvider("Anthropic", build configure)

    /// Registers the provider with settings from the given configuration,
    /// read and validated during the call.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configuration">The application configuration root.</param>
    /// <param name="configure">Adjusts the bound options, or null to keep them.</param>
    let addAnthropicFrom
        (builder: Legate.LlmBuilder, configuration: IConfiguration, configure: Action<AnthropicLlmOptions> | null)
        : unit =
        ArgumentNullException.ThrowIfNull(builder)
        ArgumentNullException.ThrowIfNull(configuration)
        builder.AddProvider(build configure (configuration.GetSection AnthropicLlmOptions.ConfigurationSectionPath))

/// Extension methods registering the native Anthropic provider on
/// <see cref="T:Legate.LlmBuilder" /> (<c>builder.Llm.AddAnthropic()</c>).
/// The provider binds its <c>Legate:Llm:Providers:Anthropic</c> section
/// (notably <c>ApiKey</c>) over the native defaults; SDK retries stay
/// disabled and only the configured network timeout applies. Without a
/// configuration argument, the section comes from the configuration Legate
/// uses, and invalid settings fail at startup. Do not register this together
/// with the OpenAI-compatible <c>AddAnthropicCompatible</c> preset under the
/// same id: both claim <c>anthropic</c> and the last registration wins.
[<Sealed; AbstractClass; Extension>]
type AnthropicLlmBuilderExtensions =

    /// Registers the native Anthropic provider (<c>anthropic</c>,
    /// <c>claude-sonnet-5</c>) bound from
    /// <c>Legate:Llm:Providers:Anthropic</c>, over the official Anthropic
    /// SDK with thinking blocks surfaced as reasoning content.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    [<Extension>]
    static member AddAnthropic(builder: Legate.LlmBuilder) : unit =
        AnthropicRegistration.addAnthropic (builder, null)

    /// Registers the native Anthropic provider bound from
    /// <c>Legate:Llm:Providers:Anthropic</c>, adjusted by the callback.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configure">Adjusts the bound options when the host starts.</param>
    [<Extension>]
    static member AddAnthropic(builder: Legate.LlmBuilder, configure: Action<AnthropicLlmOptions>) : unit =
        ArgumentNullException.ThrowIfNull(configure)
        AnthropicRegistration.addAnthropic (builder, configure)

    /// Registers the native Anthropic provider bound from
    /// <c>Legate:Llm:Providers:Anthropic</c> in the given configuration.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configuration">The application configuration root.</param>
    [<Extension>]
    static member AddAnthropic(builder: Legate.LlmBuilder, configuration: IConfiguration) : unit =
        AnthropicRegistration.addAnthropicFrom (builder, configuration, null)

    /// Registers the native Anthropic provider bound from
    /// <c>Legate:Llm:Providers:Anthropic</c> in the given configuration,
    /// adjusted by the callback.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configuration">The application configuration root.</param>
    /// <param name="configure">Adjusts the bound options before registration.</param>
    [<Extension>]
    static member AddAnthropic
        (builder: Legate.LlmBuilder, configuration: IConfiguration, configure: Action<AnthropicLlmOptions>)
        : unit =
        ArgumentNullException.ThrowIfNull(configure)
        AnthropicRegistration.addAnthropicFrom (builder, configuration, configure)
