// SPDX-License-Identifier: Apache-2.0
namespace Legate.Llm.OpenAI

open System
open System.Runtime.CompilerServices
open Microsoft.Extensions.Configuration

// Registration over LegateBuilder.Llm: AddOpenAI, AddAnthropicCompatible,
// AddOllamaCloud, and AddOpenAICompatible(name, baseUrl). Each preset binds
// its Legate:Llm:Providers:<Name> section over the preset defaults
// (endpoint, default model, timeout, reasoning flag), applies the optional
// configure callback, validates, and registers one provider instance. The
// overloads without a configuration read the section when the host starts;
// the ones with it read it during the call. Use 127.0.0.1, never localhost,
// for loopback base URLs.

/// Binds one preset's <c>Legate:Llm:Providers:&lt;Name&gt;</c> section over
/// its defaults and registers the provider. Internal.
module internal Registration =

    /// Binds the section over the preset defaults, applies the callback,
    /// validates, and builds the provider.
    /// <param name="preset">The preset defaults to bind over.</param>
    /// <param name="configure">Adjusts the bound options, or null to keep them.</param>
    /// <param name="section">The preset's settings section.</param>
    let private build
        (preset: Presets.Preset)
        (configure: Action<OpenAICompatibleProviderOptions> | null)
        (section: IConfigurationSection)
        : Legate.ILlmProvider =
        let options = OpenAICompatibleProviderOptions()
        options.Endpoint <- preset.Endpoint
        options.DefaultModel <- preset.DefaultModel
        options.SupportsReasoning <- preset.Reasoning

        section.Bind(options)

        match configure with
        | null -> ()
        | callback -> callback.Invoke(options)

        match options.Validate() with
        | null -> ()
        | violation ->
            raise (InvalidOperationException($"Invalid Legate:Llm:Providers:{preset.Section}: %s{violation}"))

        OpenAICompatibleProvider(preset.Id, options)

    /// Registers the preset with the settings Legate itself uses, read when
    /// the host starts.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="preset">The preset defaults to bind over.</param>
    /// <param name="configure">Adjusts the bound options, or null to keep them.</param>
    let addPreset
        (builder: Legate.LlmBuilder, preset: Presets.Preset, configure: Action<OpenAICompatibleProviderOptions> | null)
        : unit =
        ArgumentNullException.ThrowIfNull(builder)
        builder.AddProvider(preset.Section, build preset configure)

    /// Registers the preset with settings from the given configuration, read
    /// and validated during the call.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configuration">The application configuration root.</param>
    /// <param name="preset">The preset defaults to bind over.</param>
    /// <param name="configure">Adjusts the bound options, or null to keep them.</param>
    let addPresetFrom
        (
            builder: Legate.LlmBuilder,
            configuration: IConfiguration,
            preset: Presets.Preset,
            configure: Action<OpenAICompatibleProviderOptions> | null
        ) : unit =
        ArgumentNullException.ThrowIfNull(builder)
        ArgumentNullException.ThrowIfNull(configuration)
        builder.AddProvider(build preset configure (configuration.GetSection $"Legate:Llm:Providers:{preset.Section}"))

/// Extension methods registering the OpenAI-compatible provider presets on
/// <see cref="T:Legate.LlmBuilder" /> (<c>builder.Llm.AddOpenAI()</c>).
/// Every preset binds its <c>Legate:Llm:Providers:&lt;Name&gt;</c> section
/// (notably <c>ApiKey</c>) over the preset defaults; SDK retries stay
/// disabled and only the configured network timeout applies. Without a
/// configuration argument, the section comes from the configuration Legate
/// uses, and invalid settings fail at startup.
[<Sealed; AbstractClass; Extension>]
type OpenAILlmBuilderExtensions =

    /// Registers the OpenAI preset (<c>openai</c>,
    /// <c>https://api.openai.com/v1</c>, <c>gpt-4o-mini</c>) bound from
    /// <c>Legate:Llm:Providers:OpenAI</c>.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    [<Extension>]
    static member AddOpenAI(builder: Legate.LlmBuilder) : unit =
        Registration.addPreset (builder, Presets.OpenAI, null)

    /// Registers the OpenAI preset bound from
    /// <c>Legate:Llm:Providers:OpenAI</c>, adjusted by the callback.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configure">Adjusts the bound options when the host starts.</param>
    [<Extension>]
    static member AddOpenAI(builder: Legate.LlmBuilder, configure: Action<OpenAICompatibleProviderOptions>) : unit =
        ArgumentNullException.ThrowIfNull(configure)
        Registration.addPreset (builder, Presets.OpenAI, configure)

    /// Registers the OpenAI preset bound from
    /// <c>Legate:Llm:Providers:OpenAI</c> in the given configuration.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configuration">The application configuration root.</param>
    [<Extension>]
    static member AddOpenAI(builder: Legate.LlmBuilder, configuration: IConfiguration) : unit =
        Registration.addPresetFrom (builder, configuration, Presets.OpenAI, null)

    /// Registers the OpenAI preset bound from
    /// <c>Legate:Llm:Providers:OpenAI</c> in the given configuration,
    /// adjusted by the callback.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configuration">The application configuration root.</param>
    /// <param name="configure">Adjusts the bound options before registration.</param>
    [<Extension>]
    static member AddOpenAI
        (builder: Legate.LlmBuilder, configuration: IConfiguration, configure: Action<OpenAICompatibleProviderOptions>)
        : unit =
        ArgumentNullException.ThrowIfNull(configure)
        Registration.addPresetFrom (builder, configuration, Presets.OpenAI, configure)

    /// Registers the Anthropic compatible preset (<c>anthropic</c>, the
    /// Anthropic OpenAI-compatible v1 endpoint, <c>claude-sonnet</c>)
    /// bound from <c>Legate:Llm:Providers:Anthropic</c>. Compatible-shape
    /// payloads only; the native provider lives in
    /// <c>Legate.Llm.Anthropic</c> (<c>builder.Llm.AddAnthropic()</c>).
    /// Do not register both under <c>anthropic</c>: the last registration
    /// wins.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    [<Extension>]
    static member AddAnthropicCompatible(builder: Legate.LlmBuilder) : unit =
        Registration.addPreset (builder, Presets.Anthropic, null)

    /// Registers the Anthropic compatible preset bound from
    /// <c>Legate:Llm:Providers:Anthropic</c>, adjusted by the callback.
    /// Compatible-shape payloads only; for the native provider see
    /// <c>Legate.Llm.Anthropic</c>.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configure">Adjusts the bound options when the host starts.</param>
    [<Extension>]
    static member AddAnthropicCompatible
        (builder: Legate.LlmBuilder, configure: Action<OpenAICompatibleProviderOptions>)
        : unit =
        ArgumentNullException.ThrowIfNull(configure)
        Registration.addPreset (builder, Presets.Anthropic, configure)

    /// Registers the Anthropic compatible preset bound from
    /// <c>Legate:Llm:Providers:Anthropic</c> in the given configuration.
    /// Compatible-shape payloads only; for the native provider see
    /// <c>Legate.Llm.Anthropic</c>.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configuration">The application configuration root.</param>
    [<Extension>]
    static member AddAnthropicCompatible(builder: Legate.LlmBuilder, configuration: IConfiguration) : unit =
        Registration.addPresetFrom (builder, configuration, Presets.Anthropic, null)

    /// Registers the Anthropic compatible preset bound from
    /// <c>Legate:Llm:Providers:Anthropic</c> in the given configuration,
    /// adjusted by the callback. Compatible-shape payloads only; for the
    /// native provider see <c>Legate.Llm.Anthropic</c>.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configuration">The application configuration root.</param>
    /// <param name="configure">Adjusts the bound options before registration.</param>
    [<Extension>]
    static member AddAnthropicCompatible
        (builder: Legate.LlmBuilder, configuration: IConfiguration, configure: Action<OpenAICompatibleProviderOptions>)
        : unit =
        ArgumentNullException.ThrowIfNull(configure)
        Registration.addPresetFrom (builder, configuration, Presets.Anthropic, configure)

    /// Registers the Ollama Cloud preset (<c>ollamacloud</c>,
    /// <c>https://ollama.com/v1</c>, <c>gpt-oss:120b</c>) bound from
    /// <c>Legate:Llm:Providers:OllamaCloud</c>. Local Ollama goes through
    /// <c>AddOpenAICompatible</c> with a loopback base URL instead.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    [<Extension>]
    static member AddOllamaCloud(builder: Legate.LlmBuilder) : unit =
        Registration.addPreset (builder, Presets.OllamaCloud, null)

    /// Registers the Ollama Cloud preset bound from
    /// <c>Legate:Llm:Providers:OllamaCloud</c>, adjusted by the callback.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configure">Adjusts the bound options when the host starts.</param>
    [<Extension>]
    static member AddOllamaCloud
        (builder: Legate.LlmBuilder, configure: Action<OpenAICompatibleProviderOptions>)
        : unit =
        ArgumentNullException.ThrowIfNull(configure)
        Registration.addPreset (builder, Presets.OllamaCloud, configure)

    /// Registers the Ollama Cloud preset bound from
    /// <c>Legate:Llm:Providers:OllamaCloud</c> in the given configuration.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configuration">The application configuration root.</param>
    [<Extension>]
    static member AddOllamaCloud(builder: Legate.LlmBuilder, configuration: IConfiguration) : unit =
        Registration.addPresetFrom (builder, configuration, Presets.OllamaCloud, null)

    /// Registers the Ollama Cloud preset bound from
    /// <c>Legate:Llm:Providers:OllamaCloud</c> in the given configuration,
    /// adjusted by the callback.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configuration">The application configuration root.</param>
    /// <param name="configure">Adjusts the bound options before registration.</param>
    [<Extension>]
    static member AddOllamaCloud
        (builder: Legate.LlmBuilder, configuration: IConfiguration, configure: Action<OpenAICompatibleProviderOptions>)
        : unit =
        ArgumentNullException.ThrowIfNull(configure)
        Registration.addPresetFrom (builder, configuration, Presets.OllamaCloud, configure)

    /// Registers a compatible provider under <paramref name="providerName" />
    /// with <paramref name="baseUrl" /> as its endpoint default, bound from
    /// <c>Legate:Llm:Providers:&lt;providerName&gt;</c>. Covers any
    /// OpenAI-compatible endpoint, including local Ollama (use
    /// <c>127.0.0.1</c>, never <c>localhost</c>). The default model comes
    /// from configuration or the callback overload.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="providerName">The configuration section name, and in lower case the provider id: one segment, no whitespace or slashes.</param>
    /// <param name="baseUrl">The OpenAI-compatible base URL default.</param>
    [<Extension>]
    static member AddOpenAICompatible(builder: Legate.LlmBuilder, providerName: string, baseUrl: string) : unit =
        Registration.addPreset (builder, Presets.compatible providerName baseUrl, null)

    /// Registers a compatible provider under <paramref name="providerName" />
    /// with <paramref name="baseUrl" /> as its endpoint default, bound from
    /// <c>Legate:Llm:Providers:&lt;providerName&gt;</c> and adjusted by the
    /// callback (notably the default model).
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="providerName">The configuration section name, and in lower case the provider id: one segment, no whitespace or slashes.</param>
    /// <param name="baseUrl">The OpenAI-compatible base URL default.</param>
    /// <param name="configure">Adjusts the bound options when the host starts.</param>
    [<Extension>]
    static member AddOpenAICompatible
        (
            builder: Legate.LlmBuilder,
            providerName: string,
            baseUrl: string,
            configure: Action<OpenAICompatibleProviderOptions>
        ) : unit =
        ArgumentNullException.ThrowIfNull(configure)
        Registration.addPreset (builder, Presets.compatible providerName baseUrl, configure)

    /// Registers a compatible provider under <paramref name="providerName" />
    /// with <paramref name="baseUrl" /> as its endpoint default, bound from
    /// <c>Legate:Llm:Providers:&lt;providerName&gt;</c> in the given
    /// configuration. The default model comes from configuration or the
    /// callback overload.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configuration">The application configuration root.</param>
    /// <param name="providerName">The configuration section name, and in lower case the provider id: one segment, no whitespace or slashes.</param>
    /// <param name="baseUrl">The OpenAI-compatible base URL default.</param>
    [<Extension>]
    static member AddOpenAICompatible
        (builder: Legate.LlmBuilder, configuration: IConfiguration, providerName: string, baseUrl: string)
        : unit =
        Registration.addPresetFrom (builder, configuration, Presets.compatible providerName baseUrl, null)

    /// Registers a compatible provider under <paramref name="providerName" />
    /// with <paramref name="baseUrl" /> as its endpoint default, bound from
    /// <c>Legate:Llm:Providers:&lt;providerName&gt;</c> in the given
    /// configuration and adjusted by the callback (notably the default
    /// model).
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configuration">The application configuration root.</param>
    /// <param name="providerName">The configuration section name, and in lower case the provider id: one segment, no whitespace or slashes.</param>
    /// <param name="baseUrl">The OpenAI-compatible base URL default.</param>
    /// <param name="configure">Adjusts the bound options before registration.</param>
    [<Extension>]
    static member AddOpenAICompatible
        (
            builder: Legate.LlmBuilder,
            configuration: IConfiguration,
            providerName: string,
            baseUrl: string,
            configure: Action<OpenAICompatibleProviderOptions>
        ) : unit =
        ArgumentNullException.ThrowIfNull(configure)
        Registration.addPresetFrom (builder, configuration, Presets.compatible providerName baseUrl, configure)
