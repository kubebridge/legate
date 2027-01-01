// SPDX-License-Identifier: Apache-2.0
namespace Legate.Storage.Migrations

open System
open System.Runtime.CompilerServices
open FluentMigrator.Runner
open Microsoft.Extensions.DependencyInjection

// Runner wiring for the shared Legate migrations. Providers (SQLite,
// Postgres) call AddLegateMigrations when RunMigrations is true and add
// their own processor and connection string with a second ConfigureRunner;
// hosts with their own runner reference this package and do the same. The
// wiring is processor-free on purpose: this assembly must not drag a
// database driver into hosts that use the other provider.

// ──────────────────────────────────────────────────────────────────────────
// Overloads

/// <summary>
/// Entry points for the shared Legate migrations:
/// <c>services.AddLegateMigrations()</c> and
/// <c>services.AddLegateMigrations(options =&gt; ...)</c>. Registers the
/// FluentMigrator core, scans this assembly for migrations, and binds
/// <see cref="T:Legate.Storage.Migrations.MigrationOptions" /> through the
/// options pipeline so the migrations resolve schema and prefix from the
/// runner's service provider. The database processor and connection string
/// stay with the caller (a provider or a host with its own runner).
/// </summary>
[<Sealed; AbstractClass; Extension>]
type LegateMigrationsServiceCollectionExtensions =

    /// <summary>
    /// Registers the shared Legate migrations in
    /// <paramref name="services" /> with default options (schema
    /// <c>legate</c>, no table prefix).
    /// </summary>
    /// <param name="services">The container to add the migrations to.</param>
    [<Extension>]
    static member AddLegateMigrations(services: IServiceCollection) : unit =
        LegateMigrationsServiceCollectionExtensions.AddLegateMigrations(services, Action<MigrationOptions>(ignore))

    /// <summary>
    /// Registers the shared Legate migrations in
    /// <paramref name="services" /> and applies the host's options
    /// configuration. Invalid options fail here, at registration.
    /// </summary>
    /// <param name="services">The container to add the migrations to.</param>
    /// <param name="configure">The configuration over the migration options.</param>
    [<Extension>]
    static member AddLegateMigrations(services: IServiceCollection, configure: Action<MigrationOptions>) : unit =
        ArgumentNullException.ThrowIfNull(services)
        ArgumentNullException.ThrowIfNull(configure)

        let probe = MigrationOptions()

        configure.Invoke(probe)

        match probe.Validate() with
        | null -> ()
        | reason -> raise (ArgumentException(reason, nameof configure))

        services.AddOptions() |> ignore

        services.Configure<MigrationOptions>(configure) |> ignore

        services.AddFluentMigratorCore() |> ignore

        services.ConfigureRunner(fun builder ->
            builder.ScanIn(typeof<MigrationOptions>.Assembly).For.Migrations() |> ignore)
        |> ignore
