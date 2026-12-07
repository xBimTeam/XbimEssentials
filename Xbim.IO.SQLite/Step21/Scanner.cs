using System;
using System.Collections.Generic;
using System.Linq;
using Xbim.Common;
using Xbim.Common.Step21;
using Xbim.IO.Parser;
using Xbim.IO.Step21.Parser;

namespace Xbim.IO.SQLite
{
    internal delegate bool TryGetEntity(int label, out IPersistEntity entity);
    internal delegate bool TryGetTypedEntity(int label, short typeId, out IPersistEntity entity);

    public sealed partial class Scanner
    {
        private int _listNestLevel = -1;
        private Part21Entity CurrentInstance => _processStack.Peek();
        private readonly Stack<Part21Entity> _processStack = new Stack<Part21Entity>();
        private PropertyValue PropertyValue;
        private readonly List<int> _nestedIndex = new List<int>();
        public int[] NestedIndex { get { return _listNestLevel > 0 ? _nestedIndex.ToArray() : null; } }
        private readonly TryGetEntity _tryGetEntity;
        private readonly TryGetTypedEntity _tryGetTypedEntity;
        private readonly Func<string, IPersist> _newValueType;
        private readonly Action<IModel, int, int, string> _addError;
        private ByteBuffer _byteBuffer;
        private IDictionary<int, IPersistEntity> _localCache;
        private IDictionary<int, short> _referenceTypes;

        internal Scanner(TryGetEntity tryGetEntity, TryGetTypedEntity tryGetTypedEntity, Func<string, IPersist> newValueType, Action<IModel, int, int, string> addError, byte[] data)
        {
            _tryGetEntity = tryGetEntity;
            _tryGetTypedEntity = tryGetTypedEntity;
            _newValueType = newValueType;
            _addError = addError;
            _byteBuffer = new ByteBuffer(data);
            buffer = _byteBuffer;
        }

        private void AddError(int label, int property, string message)
        {
            var model = ((IPersistEntity)_processStack.Last().Entity).Model;
            _addError(model, label, property, message);
        }

        public void FillEntity(IPersistEntity entity, int length, IDictionary<int, IPersistEntity> localCache)
        {
            FillEntity(entity, length, localCache, null);
        }

        internal void FillEntity(IPersistEntity entity, int length, IDictionary<int, IPersistEntity> localCache, IDictionary<int, short> referenceTypes)
        {
            _localCache = localCache;

            //clean up before any run
            _processStack.Clear();
            _processStack.Push(new Part21Entity(entity));
            _listNestLevel = -1;
            _nestedIndex.Clear();

            //initialize byte buffer
            _byteBuffer.Init(length);

            buffer.Pos = 0;
            lNum = 0;
            code = '\n'; // to initialize yyline, yycol and lineStart
            GetCode();

            _referenceTypes = referenceTypes;
            try
            {
                yylex();
            }
            finally
            {
                _referenceTypes = null;
            }
        }

        private int yylabel
        {
            get
            {
                return _byteBuffer.GetLabel(tokPos, tokEPos);
            }
        }

        private void BeginList()
        {
            if (CurrentInstance.CurrentParamIndex == -1)
                CurrentInstance.CurrentParamIndex++; //first time in take the first argument

            _listNestLevel++;

            if (_listNestLevel < 2) return;

            if (_listNestLevel - 1 > _nestedIndex.Count)
                _nestedIndex.Add(0);
            else
                _nestedIndex[_listNestLevel - 2]++;
        }

        private void EndList()
        {
            _listNestLevel--;

            //we are finished with the list
            if (_listNestLevel <= 0) _nestedIndex.Clear();

            //it is the end of nested type like IFCLABEL('Some string value')
            if (_processStack.Count > 1)
                EndNestedType();
        }

        private void NextParameter()
        {
            if (_listNestLevel == 0)
            {
                CurrentInstance.CurrentParamIndex++;
            }
        }

        private void EndEntity()
        {
            //todo: check entity is finished.
        }

        private void SetIntegerValue(string value)
        {
            PropertyValue.Init(value, StepParserType.Integer);
            SetEntityParameter(value);
        }

        private void SetHexValue(string value)
        {
            PropertyValue.Init(value, StepParserType.HexaDecimal);
            SetEntityParameter(value);
        }

        private void SetFloatValue(string value)
        {
            PropertyValue.Init(value, StepParserType.Real);
            SetEntityParameter(value);
        }

        private void SetScannedStringValue()
        {
            // The generated lexer can consume subsequent parameters after a doubled backslash.
            var value = yytext;
            for (var i = 1; i < value.Length; i++)
            {
                if (value[i] == '\\' && i + 1 < value.Length)
                {
                    if (value[i + 1] == '\\')
                    {
                        i++;
                        continue;
                    }
                    if (value[i + 1] == 'S' && i + 3 < value.Length && value[i + 2] == '\\')
                    {
                        i += 3;
                        continue;
                    }
                }
                if (value[i] != '\'') continue;
                if (i + 1 < value.Length && value[i + 1] == '\'')
                {
                    i++;
                    continue;
                }
                if (i + 1 < value.Length)
                {
                    yyless(i + 1);
                    value = value.Substring(0, i + 1);
                }
                break;
            }
            SetStringValue(value);
        }

        private void SetStringValue(string value)
        {
            PropertyValue.Init(value, StepParserType.String);
            SetEntityParameter(value);
        }

        private void SetEnumValue(string value)
        {
            PropertyValue.Init(value.Trim('.'), StepParserType.Enum);
            SetEntityParameter(value);
        }

        private void SetBooleanValue(string value)
        {
            PropertyValue.Init(value, StepParserType.Boolean);
            SetEntityParameter(value);
        }

        private void SetObjectValue(int label)
        {
            try
            {
                // use local cache if available
                if (_localCache!= null && _localCache.TryGetValue(label, out IPersistEntity entity)) 
                {
                    //set value
                    PropertyValue.Init(entity);
                    CurrentInstance.Entity.Parse(CurrentInstance.CurrentParamIndex, PropertyValue, NestedIndex);
                    return;
                }

                //get existing from model cache, or create new one
                var found = _referenceTypes != null && _referenceTypes.TryGetValue(label, out var typeId)
                    ? _tryGetTypedEntity(label, typeId, out entity)
                    : _tryGetEntity(label, out entity);
                if (!found) //if the entity could not be found it is a serious bug in the file
                {
                    var expressType = ((IPersistEntity)CurrentInstance.Entity).ExpressType;
                    var msg = $"Entity #{label} doesn't exist in the file but is referenced";
                    AddError((int)CurrentInstance.EntityLabel, CurrentInstance.CurrentParamIndex, msg);
                    AddError(label, -1, $"Entity #{label} doesn't exist in the file");
                    return;
                }

                // keep in local cache if available
                _localCache?.Add(label, entity);

                //set value
                PropertyValue.Init(entity);
                CurrentInstance.Entity.Parse(CurrentInstance.CurrentParamIndex, PropertyValue, NestedIndex);
            }
            catch (Exception e)
            {
                //it is an incompatible type for the attribute field
                var paramIndex = CurrentInstance.CurrentParamIndex;
                var expressType = ((IPersistEntity)CurrentInstance.Entity).ExpressType;
                var message = paramIndex + 1 > expressType.Properties.Count
                    ? "Number of parameters exceeds number of parameters defined in the schema: " + e.Message
                    : "Type of the referenced object is incompatible with the defined type of property: " + e.Message;
                AddError((int)CurrentInstance.EntityLabel, paramIndex, message);
            }
        }

        private void EndNestedType()
        {
            try
            {
                PropertyValue.Init(_processStack.Pop().Entity);
                if (CurrentInstance.Entity != null)
                    CurrentInstance.Entity.Parse(CurrentInstance.CurrentParamIndex, PropertyValue, NestedIndex);
            }
            catch (Exception e)
            {
                var mainEntity = _processStack.Last();
                AddError((int)mainEntity.EntityLabel, mainEntity.CurrentParamIndex,
                    "Failed to set the value of nested type:" + e.Message);
            }
        }

        private void BeginNestedType(string value)
        {
            var persist = _newValueType(value);
            _processStack.Push(new Part21Entity(persist));
        }

        private void SetEntityParameter(string value)
        {
            try
            {
                if (CurrentInstance.Entity != null)
                    CurrentInstance.Entity.Parse(CurrentInstance.CurrentParamIndex, PropertyValue, NestedIndex);
            }
            catch (Exception e)
            {
                var mainEntity = _processStack.Last();
                AddError((int)mainEntity.EntityLabel, mainEntity.CurrentParamIndex,
                     "Failed to set the parameter: " + e.Message);
            }

        }



    }
}
