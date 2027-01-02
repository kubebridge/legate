// SPDX-License-Identifier: Apache-2.0
namespace Legate.Llm

open System
open System.Runtime.CompilerServices
open Legate
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection

/// Binds the <c>Legate:Llm:Providers:Google</c> section and builds the
/// provider. Internal.
module internal GoogleRegistration =

    /// Binds the section over the defaults, applies the callback, and builds
    /// the provider.
    /// <param name="configure">Adjusts the bound options, or null to keep them.</param>
    /// <param name="section">The provider's settings section.</param>
    let build (configure: Action<GoogleLlmOptions> | null) (section: IConfigurationSection) : ILlmProvider =
        let options = GoogleLlmOptions()
        section.Bind(options)

        match configure with
        | null -> ()
        | callback -> callback.Invoke(options)

        GoogleProvider(options)

/// Extension methods registering the Google Gemini provider on
/// <see cref="T:Legate.LlmBuilder" /> (<c>builder.Llm.AddGoogle()</c>). The
/// provider binds its <c>Legate:Llm:Providers:Google</c> section (notably
/// <c>ApiKey</c>) over the defaults. Without a configuration argument, the
/// section comes from the configuration Legate uses.
[<Sealed; AbstractClass; Extension>]
type GoogleLlmBuilderExtensions =

    /// Registers the Google Gemini provider (<c>google</c>,
    /// <c>gemini-3.8-flash</c>) bound from
    /// <c>Legate:Llm:Providers:Google</c>.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    [<Extension>]
    static member AddGoogle(builder: LlmBuilder) : unit =
        ArgumentNullException.ThrowIfNull(builder)
        builder.AddProvider("Google", GoogleRegistration.build null)

    /// Registers the Google Gemini provider bound from
    /// <c>Legate:Llm:Providers:Google</c>, adjusted by the callback.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configure">Adjusts the bound options when the host starts.</param>
    [<Extension>]
    static member AddGoogle(builder: LlmBuilder, configure: Action<GoogleLlmOptions>) : unit =
        ArgumentNullException.ThrowIfNull(builder)
        ArgumentNullException.ThrowIfNull(configure)
        builder.AddProvider("Google", GoogleRegistration.build configure)

    /// Registers the Google Gemini provider bound from
    /// <c>Legate:Llm:Providers:Google</c> in the given configuration.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configuration">The application configuration root.</param>
    [<Extension>]
    static member AddGoogle(builder: LlmBuilder, configuration: IConfiguration) : unit =
        ArgumentNullException.ThrowIfNull(builder)
        ArgumentNullException.ThrowIfNull(configuration)

        builder.AddProvider(
            GoogleRegistration.build null (configuration.GetSection GoogleLlmOptions.ConfigurationSectionPath)
        )

    /// Registers the Google Gemini provider bound from
    /// <c>Legate:Llm:Providers:Google</c> in the given configuration,
    /// adjusted by the callback.
    /// <param name="builder">The LLM builder receiving the provider.</param>
    /// <param name="configuration">The application configuration root.</param>
    /// <param name="configure">Adjusts the bound options before registration.</param>
    [<Extension>]
    static member AddGoogle
        (builder: LlmBuilder, configuration: IConfiguration, configure: Action<GoogleLlmOptions>)
        : unit =
        ArgumentNullException.ThrowIfNull(builder)
        ArgumentNullException.ThrowIfNull(configuration)
        ArgumentNullException.ThrowIfNull(configure)

        builder.AddProvider(
            GoogleRegistration.build configure (configuration.GetSection GoogleLlmOptions.ConfigurationSectionPath)
        )

/// Registers the Google Gemini provider directly on the container. Prefer
/// <see cref="T:Legate.Llm.GoogleLlmBuilderExtensions" />, which matches the
/// other providers.
type GoogleServiceCollectionExtensions =

    /// Registers the Google Gemini provider from a configuration section:
    /// binds the section onto GoogleLlmOptions (missing section means
    /// defaults) and registers the options plus the provider as an
    /// ILlmProvider singleton.
    /// <param name="services">The container to add the provider to.</param>
    /// <param name="section">The <c>Legate:Llm:Providers:Google</c> configuration section to bind.</param>
    [<Extension>]
    static member AddGoogle(services: IServiceCollection, section: IConfigurationSection) : unit =
        ArgumentNullException.ThrowIfNull(services)
        ArgumentNullException.ThrowIfNull(section)

        let bound: GoogleLlmOptions | null = section.Get<GoogleLlmOptions>()

        let options =
            match bound with
            | null -> GoogleLlmOptions()
            | configured -> configured

        services.AddSingleton<GoogleLlmOptions>(options) |> ignore
        services.AddSingleton<ILlmProvider, GoogleProvider>() |> ignore

    /// Registers the Google Gemini provider from the application
    /// configuration: reads the
    /// <c>Legate:Llm:Providers:Google</c> section and delegates to the
    /// section overload.
    /// <param name="services">The container to add the provider to.</param>
    /// <param name="configuration">The application configuration holding the provider section.</param>
    [<Extension>]
    static member AddGoogle(services: IServiceCollection, configuration: IConfiguration) : unit =
        ArgumentNullException.ThrowIfNull(services)
        ArgumentNullException.ThrowIfNull(configuration)

        GoogleServiceCollectionExtensions.AddGoogle(
            services,
            configuration.GetSection(GoogleLlmOptions.ConfigurationSectionPath)
        )
