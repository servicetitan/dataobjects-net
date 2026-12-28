// Copyright (C) 2009-2022 Xtensive LLC.
// This code is distributed under MIT license terms.
// See the License.txt file in the project root for more information.
// Created by: Denis Krjuchkov
// Created:    2009.08.14

using System.Data.Common;
using System.Linq.Expressions;
using System.Reflection;
using Xtensive.Core;
using Xtensive.Linq;
using Xtensive.Orm.Logging;
using Xtensive.Orm.Configuration;
using Xtensive.Orm.Model;
using Xtensive.Reflection;
using Xtensive.Sql;
using Xtensive.Sql.Compiler;
using Xtensive.Sql.Info;
using Xtensive.Sql.Model;
using Xtensive.Tuples;

namespace Xtensive.Orm.Providers
{
  /// <summary>
  /// SQL storage driver.
  /// </summary>
  public sealed partial class StorageDriver
  {
    private static readonly MethodInfo FactoryCreatorMethod = typeof(StorageDriver)
      .GetMethod(nameof(CreateNewAccessor), BindingFlags.Static | BindingFlags.NonPublic);

    private readonly DomainConfiguration configuration;
    private readonly SqlDriver underlyingDriver;

    private readonly SqlTranslator translator;
    public SqlTranslator Translator => translator;

    private readonly TypeMappingRegistry allMappings;
    private readonly bool isLoggingEnabled;
    private readonly bool hasSavepoints;
    private readonly SqlCompilerConfiguration options;

    private readonly IReadOnlyDictionary<Type, Func<IDbConnectionAccessor>> connectionAccessorFactories;

    public ProviderInfo ProviderInfo { get; private set; }

    public StorageExceptionBuilder ExceptionBuilder { get; private set; }

    public ServerInfo ServerInfo { get; private set; }

    public string BuildBatch(IReadOnlyList<string> statements)
    {
      return translator.BuildBatch(statements);
    }

    public string BuildParameterReference(string parameterName)
    {
      return translator.ParameterPrefix + parameterName;
    }

    public DefaultSchemaInfo GetDefaultSchema(SqlConnection connection) =>
      underlyingDriver.GetDefaultSchema(connection);

    public Task<DefaultSchemaInfo> GetDefaultSchemaAsync(SqlConnection connection, CancellationToken token) =>
      underlyingDriver.GetDefaultSchemaAsync(connection, token);

    public SqlExtractionResult Extract(SqlConnection connection, IEnumerable<SqlExtractionTask> tasks)
    {
      var result = underlyingDriver.Extract(connection, tasks);
      FixExtractionResult(result);
      return result;
    }

    public async Task<SqlExtractionResult> ExtractAsync(
      SqlConnection connection, IEnumerable<SqlExtractionTask> tasks, CancellationToken token)
    {
      var result = await underlyingDriver.ExtractAsync(connection, tasks, token).ConfigureAwaitFalse();
      FixExtractionResult(result);
      return result;
    }

    public SqlCompilationResult Compile(ISqlCompileUnit statement) => underlyingDriver.Compile(statement, options);

    public DbDataReaderAccessor GetDataReaderAccessor(in TupleDescriptor descriptor)
    {
      var readers = new Func<DbDataReader, int, object>[descriptor.Count];
      for (int i = 0, n = descriptor.Count; i < n; ++i) {
        readers[i] = GetTypeMapping(descriptor[i]).ValueReader;
      }
      return new DbDataReaderAccessor(descriptor, allMappings.Mapper, readers);
    }

    public StorageDriver CreateNew(Domain domain)
    {
      ArgumentNullException.ThrowIfNull(domain);
      return new StorageDriver(underlyingDriver, ProviderInfo, domain.Configuration, GetModelProvider(domain), connectionAccessorFactories);
    }

    private static DomainModel GetNullModel()
    {
      return null;
    }

    private static Func<DomainModel> GetModelProvider(Domain domain)
    {
      return () => domain.Model;
    }

    private void FixExtractionResult(SqlExtractionResult result)
    {
      switch (ProviderInfo.ProviderName) {
        case WellKnown.Provider.SqlServer:
          FixExtractionResultSqlServerFamily(result);
          break;
        case WellKnown.Provider.PostgreSql:
          FixExtractionResultPostgreSql(result);
          break;
        case WellKnown.Provider.Sqlite:
          FixExtractionResultSqlite(result);
          break;
      }
    }

    private void FixExtractionResultSqlite(SqlExtractionResult result)
    {
      var tablesToFix =
        result.Catalogs
          .SelectMany(static c => c.Schemas)
          .SelectMany(static s => s.Tables)
          .Where(static t => t.Name.EndsWith("-Generator", StringComparison.Ordinal)
            && t.TableColumns.Count==1
            && t.TableColumns[0].SequenceDescriptor==null);

      foreach (var table in tablesToFix) {
        var column = table.TableColumns[0];
        column.SequenceDescriptor = new SequenceDescriptor(column, 1, 1);
      }
    }

    private void FixExtractionResultSqlServerFamily(SqlExtractionResult result)
    {
      // Don't bother about tables for diagramming

      foreach (var schema in result.Catalogs.SelectMany(static c => c.Schemas)) {
        var tables = schema.Tables;
        var sysdiagrams = tables["sysdiagrams"];
        if (sysdiagrams!=null)
          _ = tables.Remove(sysdiagrams);
      }
    }

    private void FixExtractionResultPostgreSql(SqlExtractionResult result)
    {
      var indexesToRemove = result.Catalogs
          .SelectMany(c => c.Schemas)
          .SelectMany(s => s.Tables)
          .SelectMany(t => t.Indexes)
          .Where(i => i.Columns.Any(c => c.Column is null))
          .Select(i => new { Idx = i, Owner = i.DataTable }).ToArray();

      foreach (var pair in indexesToRemove) {
        _ = pair.Owner.Indexes.Remove(pair.Idx);
      }
    }

    private IReadOnlyCollection<IDbConnectionAccessor> CreateConnectionAccessorsFast(IEnumerable<Type> connectionAccessorTypes)
    {
      if (connectionAccessorFactories == null)
        return Array.Empty<IDbConnectionAccessor>();
      var instances = new List<IDbConnectionAccessor>(connectionAccessorFactories.Count);
      foreach (var type in connectionAccessorTypes) {
        if (connectionAccessorFactories.TryGetValue(type, out var factory)) {
          instances.Add(factory());
        }
      }
      return instances.ToArray();
    }

    private static IReadOnlyCollection<IDbConnectionAccessor> CreateConnectionAccessors(IEnumerable<Type> connectionAccessorTypes,
      out IReadOnlyDictionary<Type, Func<IDbConnectionAccessor>> factories)
    {
      factories = null;

      List<IDbConnectionAccessor> instances;
      Dictionary<Type, Func<IDbConnectionAccessor>> factoriesLocal;

      if(connectionAccessorTypes is IReadOnlyCollection<Type> asCollection) {
        if (asCollection.Count == 0)
          return Array.Empty<IDbConnectionAccessor>();
        instances = new List<IDbConnectionAccessor>(asCollection.Count);
        factoriesLocal = new Dictionary<Type, Func<IDbConnectionAccessor>>(asCollection.Count);
      }
      else {
        if (connectionAccessorTypes.Any())
          return Array.Empty<IDbConnectionAccessor>();
        instances = new List<IDbConnectionAccessor>();
        factoriesLocal = new Dictionary<Type, Func<IDbConnectionAccessor>>();
      }

      foreach (var type in connectionAccessorTypes) {
        var ctor = type.GetConstructor(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        if (ctor == null) {
          throw new NotSupportedException(string.Format(Strings.ExConnectionAccessorXHasNoParameterlessConstructor, type));
        }

        var accessorFactory = (Func<IDbConnectionAccessor>) FactoryCreatorMethod.CachedMakeGenericMethodInvoker(type).Invoke(null);
        instances.Add(accessorFactory());
        factoriesLocal[type] = accessorFactory;
      }
      factories = factoriesLocal;
      return instances.ToArray();
    }

    private static class Traits<T> where T : IDbConnectionAccessor
    {
      public static readonly Func<IDbConnectionAccessor> NewAccessor = FastExpression.Lambda<Func<IDbConnectionAccessor>>(
          Expression.Convert(Expression.New(typeof(T)), typeof(IDbConnectionAccessor)))
        .Compile();
    }

    private static Func<IDbConnectionAccessor> CreateNewAccessor<T>() where T : IDbConnectionAccessor => Traits<T>.NewAccessor;

    internal Task CreateTypesIfNotExistAsync(ISqlExecutor executor) => underlyingDriver.CreateTypesIfNotExistAsync(executor);

    // Constructors

    public static StorageDriver Create(SqlDriverFactory driverFactory, DomainConfiguration configuration)
    {
      ArgumentNullException.ThrowIfNull(driverFactory);
      ArgumentNullException.ThrowIfNull(configuration);

      var accessors = CreateConnectionAccessors(configuration.Types.DbConnectionAccessors, out var factories);
      var driverConfiguration = new SqlDriverConfiguration(accessors) {
        ForcedServerVersion = configuration.ForcedServerVersion,
        ConnectionInitializationSql = configuration.ConnectionInitializationSql,
        EnsureConnectionIsAlive = configuration.EnsureConnectionIsAlive,
      };

      var driver = driverFactory.GetDriver(configuration.ConnectionInfo, driverConfiguration);
      var providerInfo = ProviderInfoBuilder.Build(configuration.ConnectionInfo.Provider, driver);

      return new StorageDriver(driver, providerInfo, configuration, GetNullModel, factories);
    }

    public static async Task<StorageDriver> CreateAsync(
      SqlDriverFactory driverFactory, DomainConfiguration configuration, CancellationToken token)
    {
      ArgumentNullException.ThrowIfNull(driverFactory);
      ArgumentNullException.ThrowIfNull(configuration);

      var accessors = CreateConnectionAccessors(configuration.Types.DbConnectionAccessors, out var factories);
      var driverConfiguration = new SqlDriverConfiguration(accessors) {
        ForcedServerVersion = configuration.ForcedServerVersion,
        ConnectionInitializationSql = configuration.ConnectionInitializationSql,
        EnsureConnectionIsAlive = configuration.EnsureConnectionIsAlive,
      };

      var driver = await driverFactory.GetDriverAsync(configuration.ConnectionInfo, driverConfiguration, token)
        .ConfigureAwaitFalse();
      var providerInfo = ProviderInfoBuilder.Build(configuration.ConnectionInfo.Provider, driver);

      return new StorageDriver(driver, providerInfo, configuration, GetNullModel, factories);
    }

    private StorageDriver(SqlDriver driver,
      ProviderInfo providerInfo,
      DomainConfiguration configuration,
      Func<DomainModel> modelProvider,
      IReadOnlyDictionary<Type,Func<IDbConnectionAccessor>> factoryCache)
    {
      underlyingDriver = driver;
      ProviderInfo = providerInfo;
      this.configuration = configuration;
      ExceptionBuilder = new StorageExceptionBuilder(driver, configuration, modelProvider);
      allMappings = underlyingDriver.TypeMappings;
      translator = underlyingDriver.Translator;
      hasSavepoints = underlyingDriver.ServerInfo.ServerFeatures.Supports(ServerFeatures.Savepoints);
      isLoggingEnabled = SqlLog.IsLogged(LogLevel.Info); // Just to cache this value
      ServerInfo = underlyingDriver.ServerInfo;
      connectionAccessorFactories = factoryCache;

      options = new SqlCompilerConfiguration {
        DatabaseQualifiedObjects = configuration.IsMultidatabase,
        ParametrizeSchemaNames = configuration.ShareQueryCacheOverNodes,
        CommentLocation = configuration.TagsLocation.ToCommentLocation(),
      };
      underlyingDriver.ValidateCompilerConfiguration(options);
    }
  }
}
