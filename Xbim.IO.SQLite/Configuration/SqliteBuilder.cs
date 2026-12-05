using Microsoft.Extensions.DependencyInjection;

namespace Xbim.Common.Configuration
{
    public interface ISqliteBuilder
    {
        IServiceCollection Services { get; }
    }

    internal sealed class SqliteBuilder : ISqliteBuilder
    {
        public SqliteBuilder(IServiceCollection services) => Services = services;

        public IServiceCollection Services { get; }
    }
}
