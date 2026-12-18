using App.StartUp.Options;
using App.StartUp.Registry;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace App.StartUp.Services;

public static class DatabaseService
{
  public static DbContextOptionsBuilder AddPostgres(
    this DbContextOptionsBuilder service,
    Dictionary<string, DatabaseOption> o,
    string key
  )
  {
    var dbOpts = o[key];
    if (Databases.AcceptedDatabase().All(x => x != key))
      throw new ApplicationException(
        $"DatabaseOption.Key (Config File) must be in Databases.List (Class): {key}"
      );
    service.UseNpgsql(ConnectionString(dbOpts));
    return service;
  }

  // Our Postgres is Neon (serverless): an idle compute suspends after ~5 min
  // and terminates every open connection (57P01 "terminating connection due
  // to administrator command"). Npgsql cannot tell a pooled connection is
  // dead until it uses it, so the first request after a suspend failed with
  // a 500. Pruning idle pooled connections well before the suspend means a
  // request after a quiet period opens a fresh connection instead.
  public const int IdleLifetimeSeconds = 60;
  public const int PruningIntervalSeconds = 10;

  public static string ConnectionString(DatabaseOption dbOpts) =>
    new NpgsqlConnectionStringBuilder
    {
      Host = dbOpts.Host,
      Port = dbOpts.Port,
      Database = dbOpts.Database,
      Username = dbOpts.User,
      Password = dbOpts.Password,
      ConnectionIdleLifetime = IdleLifetimeSeconds,
      ConnectionPruningInterval = PruningIntervalSeconds,
    }.ConnectionString;
}
