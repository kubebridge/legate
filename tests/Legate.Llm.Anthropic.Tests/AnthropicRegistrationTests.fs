// SPDX-License-Identifier: Apache-2.0
module Legate.Llm.Anthropic.Tests.AnthropicRegistrationTests

open System
open System.Collections.Generic
open FsUnit.Xunit
open Legate
open Legate.Llm
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Xunit

// Registration coverage for the native provider: AddAnthropic binds
// Legate:Llm:Providers:Anthropic and registers one provider instance.
// Scripted transports only; the canned key never leaves the test.

// ──────────────────────────────────────────────────────────────────────────
// Helpers

/// Builds the application configuration root from in-memory pairs.
let private buildConfig (pairs: (string * string) seq) : IConfiguration =
    let keyValues =
        pairs
        |> Seq.map (fun (key, value) -> KeyValuePair<string, string>(key, value))
        |> Seq.toArray

    ConfigurationBuilder().AddInMemoryCollection(keyValues).Build() :> IConfiguration

/// Registers through the callback and returns the single provider.
let private registerSingle (configure: LegateBuilder -> unit) : ILlmProvider =
    let services = ServiceCollection()
    let builder = LegateBuilder(services)
    configure builder

    use provider = services.BuildServiceProvider()
    provider.GetServices<ILlmProvider>() |> Seq.exactlyOne

// ──────────────────────────────────────────────────────────────────────────
// Registration

[<Fact>]
let ``AddAnthropic registers the native provider bound from configuration`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:Anthropic:ApiKey", "canned-key"
            ]

    let provider = registerSingle (fun builder -> builder.Llm.AddAnthropic(config))

    provider.Id |> should equal "anthropic"
    provider.DefaultModel |> should equal AnthropicLlmOptions.DefaultModel
    provider.Capabilities.Streaming |> should equal true
    provider.Capabilities.Reasoning |> should equal true
    provider.Capabilities.ToolCalling |> should equal true

[<Fact>]
let ``AddAnthropic honours configuration overrides`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:Anthropic:ApiKey", "canned-key"
                "Legate:Llm:Providers:Anthropic:Model", "claude-sonnet-4-5-20250929"
            ]

    let provider = registerSingle (fun builder -> builder.Llm.AddAnthropic(config))

    provider.DefaultModel |> should equal "claude-sonnet-4-5-20250929"

[<Theory>]
[<InlineData("true", true)>]
[<InlineData("false", false)>]
let ``PromptCaching can be set in the configuration`` (value: string) (expected: bool) =
    let options = AnthropicLlmOptions()
    options.PromptCaching |> should equal true

    buildConfig
        [
            "Legate:Llm:Providers:Anthropic:PromptCaching", value
        ]
    |> fun config -> config.GetSection(AnthropicLlmOptions.ConfigurationSectionPath).Bind options

    options.PromptCaching |> should equal expected

[<Fact>]
let ``AddAnthropic honours the configure callback`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:Anthropic:ApiKey", "canned-key"
            ]

    let provider =
        registerSingle (fun builder ->
            builder.Llm.AddAnthropic(
                config,
                Action<AnthropicLlmOptions>(fun options -> options.Model <- "claude-sonnet-4-5-20250929")
            ))

    provider.DefaultModel |> should equal "claude-sonnet-4-5-20250929"

[<Fact>]
let ``AddAnthropic without a model fails validation`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:Anthropic:ApiKey", "canned-key"
                "Legate:Llm:Providers:Anthropic:Model", "   "
            ]

    let services = ServiceCollection()
    let builder = LegateBuilder(services)

    Assert.Throws<InvalidOperationException>(fun () -> builder.Llm.AddAnthropic(config))
    |> ignore

[<Fact>]
let ``Registration takes an F# function for the options`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:Anthropic:ApiKey", "canned-key"
            ]

    let services = ServiceCollection()
    let builder = LegateBuilder(services)

    builder.Llm.AddAnthropic(config, (fun options -> options.Model <- "claude-sonnet-4-5-20250929"))

    use provider = services.BuildServiceProvider()

    provider.GetServices<ILlmProvider>()
    |> Seq.map (fun registered -> registered.Id)
    |> Seq.toList
    |> should equal [ "anthropic" ]

[<Fact>]
let ``AddAnthropic reads the application configuration`` () =
    let config =
        buildConfig
            [
                "Legate:Llm:Providers:Anthropic:Model", "claude-sonnet-4-5-20250929"
            ]

    let provider =
        registerSingle (fun builder ->
            builder.Services.AddSingleton<IConfiguration>(config) |> ignore
            builder.Llm.AddAnthropic())

    provider.DefaultModel |> should equal "claude-sonnet-4-5-20250929"

[<Fact>]
let ``AddAnthropic takes an F# function without a configuration`` () =
    let provider =
        registerSingle (fun builder -> builder.Llm.AddAnthropic(fun options -> options.Model <- "claude-opus-4-6"))

    provider.DefaultModel |> should equal "claude-opus-4-6"
