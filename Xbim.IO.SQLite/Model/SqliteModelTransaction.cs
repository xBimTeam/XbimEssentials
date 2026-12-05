using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using Xbim.Common;
using Xbim.Common.Exceptions;

namespace Xbim.IO.SQLite
{
    internal class SqliteModelTransaction : GraphDbTransaction
    {
        private readonly Action<ChangeType, IPersistEntity, int> _handleEntityChange;
        private readonly Action _flush;
        private readonly Action _clearTransaction;
        private readonly List<Action> _undoActions = new();

        internal SqliteModelTransaction(SqliteGraphDatabase db, SqliteTransaction dbTransaction,
            Action<ChangeType, IPersistEntity, int> handleEntityChange, Action flush, Action clearTransaction)
            : base(db, dbTransaction)
        {
            _handleEntityChange = handleEntityChange;
            _flush = flush;
            _clearTransaction = clearTransaction;
        }
        
        public override void DoReversibleAction(Action doAction, Action undoAction, IPersistEntity entity, ChangeType changeType, int property)
        {
            if (!IsTransactionOpen)
                throw new Exception("Transaction is closed already");
                
            OnEntityChanging(entity, changeType, property);
            doAction();
            _undoActions.Add(undoAction);
            OnEntityChanged(entity, changeType, property);
            _handleEntityChange(changeType, entity, property);
        } 

        public override void Commit()
        {
            _flush();
            base.Commit();
            _clearTransaction();
        }
        
        public override void Rollback()
        {
            try
            {
                for (var i = _undoActions.Count - 1; i >= 0; i--)
                    _undoActions[i]?.Invoke();

                base.Rollback();
                _clearTransaction();
            }
            catch (Exception e)
            {
                throw new XbimException
                    ("It wasn't possible to roll back transaction '" + Name, e);
            }
        }
        
        protected override void Dispose(bool disposing)
        {
            try
            {
                if (IsTransactionOpen)
                {
                    Rollback();
                    base.Dispose();
                }
                _undoActions.Clear();
            }
            finally
            {
                IsTransactionOpen = false;
                base.Dispose(disposing);
            }
        }
        
    }
}