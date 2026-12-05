using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xbim.IO;
using Xbim.IO.SQLite;

namespace Xbim.Common.Configuration
{
    public static class SqliteModelConfigurationBuilderExtensions
    {
        public static IXbimConfigurationBuilder AddSqliteModel(this IXbimConfigurationBuilder builder)
            => builder.AddSqliteModel(_ => { });

        public static IXbimConfigurationBuilder AddSqliteModel(this IXbimConfigurationBuilder builder, Action<ISqliteBuilder> configure)
        {
            if (builder == null) throw new ArgumentNullException(nameof(builder));
            if (configure == null) throw new ArgumentNullException(nameof(configure));

            builder.Services.TryAddSingleton<IModelProvider, SqliteModelProvider>();
            configure(new SqliteBuilder(builder.Services));
            return builder;
        }
    }
}
