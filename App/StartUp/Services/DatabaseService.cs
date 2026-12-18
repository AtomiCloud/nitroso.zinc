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
  // a 500. Npgsql samples idle connections every PruningInterval and closes
  // them per IdleLifetime window, so an idle pool drains to MinPoolSize (0)
  // within ~2 x IdleLifetime (~120 s), well before a 300 s suspend. A request
  // after a quiet period therefore opens a fresh connection. (Npgsql also
  // clears the pool on a 57P01, so a non-idle Neon restart costs at most one
  // failed request per pod.)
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
      MinPoolSize = 0,
    }.ConnectionString;
}
