using System;
using System.Collections.Generic;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xbim.Common;
using Xbim.IO.SQLite;
using Xunit;

namespace Xbim.IO.SQLite.Tests
{
    public class SqliteModelTransactionTests
    {
        private sealed class TestDatabase : SqliteGraphDatabase
        {
            public TestDatabase() : base(nameof(TestDatabase)) { }

            public SqliteTransaction BeginSqliteTransaction() => writeConnection.BeginTransaction();
        }

        [Fact]
        public void Commit_FlushesChangesAndClearsTransaction()
        {
            using var db = new TestDatabase();
            db.Open();
            var calls = new List<string>();
            using var transaction = new SqliteModelTransaction(db, db.BeginSqliteTransaction(),
                (change, entity, property) => calls.Add($"changed:{change}:{property}"),
                () => { calls.Add("flush"); db.UpsertSetting("key", "value"); },
                () => calls.Add("clear"));
            transaction.EntityChanging += (entity, change, property) => calls.Add("changing");
            transaction.EntityChanged += (entity, change, property) => calls.Add("changed-event");
            transaction.DoReversibleAction(() => calls.Add("action"), () => calls.Add("undo"), null, ChangeType.Modified, 3);

            transaction.Commit();

            calls.Should().Equal("changing", "action", "changed-event", "changed:Modified:3", "flush", "clear");
            db.GetSetting("key").Should().Be("value");
            db.CurrentTransaction.Should().BeNull();
        }

        [Fact]
        public void Rollback_UndoesActionsAndRollsBackDatabaseWithoutFlushing()
        {
            using var db = new TestDatabase();
            db.Open();
            var calls = new List<string>();
            using var transaction = new SqliteModelTransaction(db, db.BeginSqliteTransaction(),
                (change, entity, property) => calls.Add("changed"),
                () => calls.Add("flush"),
                () => calls.Add("clear"));
            transaction.DoReversibleAction(() => db.UpsertSetting("key", "value"), () => calls.Add("undo"), null, ChangeType.New, 0);

            transaction.Rollback();

            calls.Should().Equal("changed", "undo", "clear");
            db.GetSetting("key").Should().BeNull();
            db.CurrentTransaction.Should().BeNull();
        }

        [Fact]
        public void Dispose_OpenTransactionRollsBack()
        {
            using var db = new TestDatabase();
            db.Open();
            var calls = new List<string>();
            using (var transaction = new SqliteModelTransaction(db, db.BeginSqliteTransaction(),
                (change, entity, property) => { }, () => calls.Add("flush"), () => calls.Add("clear")))
            {
                transaction.DoReversibleAction(() => db.UpsertSetting("key", "value"), () => calls.Add("undo"), null, ChangeType.New, 0);
            }

            calls.Should().Equal("undo", "clear");
            db.GetSetting("key").Should().BeNull();
            db.CurrentTransaction.Should().BeNull();
        }
    }
}
