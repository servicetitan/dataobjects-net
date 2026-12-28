// Copyright (C) 2009-2026 Xtensive LLC.
// This code is distributed under MIT license terms.
// See the License.txt file in the project root for more information.
// Created by: Alexis Kochetov
// Created:    2009.02.27

using System.Buffers;
using System.Collections.Frozen;
using System.Linq.Expressions;
using System.Reflection;
using Xtensive.Collections;
using Xtensive.Core;
using Xtensive.Linq;
using Xtensive.Orm.Configuration;
using Xtensive.Orm.Internals;
using Xtensive.Orm.Linq.Expressions;
using Xtensive.Orm.Linq.Expressions.Visitors;
using Xtensive.Orm.Linq.Model;
using Xtensive.Orm.Linq.Rewriters;
using Xtensive.Orm.Model;
using Xtensive.Orm.Rse;
using Xtensive.Orm.Rse.Providers;
using Xtensive.Reflection;
using Tuple = Xtensive.Tuples.Tuple;
using TypeInfo = Xtensive.Orm.Model.TypeInfo;

namespace Xtensive.Orm.Linq
{
  internal sealed partial class Translator : QueryableVisitor
  {
    private static readonly FrozenDictionary<string, ResultAccessMethod> ResultAccessMethodMap = Enum.GetValues<ResultAccessMethod>().ToFrozenDictionary(o => o.ToString());

    private static readonly IReadOnlySet<int> EmptyIntSet = new HashSet<int>();

    private static readonly Type IEnumerableOfKeyType = typeof(IEnumerable<Key>);
    private static readonly IReadOnlyList<ParameterExpression> TupleParameters = [QueryHelper.TupleParameter];
    private static readonly IReadOnlyList<ParameterExpression> ParameterContextContextParameters = [Expression.Parameter(WellKnownOrmTypes.ParameterContext, "context")];
    private static readonly Type GenericFuncDefType = typeof(Func<>);
    private static readonly ParameterExpression ParameterContextContextParameter = Expression.Parameter(WellKnownOrmTypes.ParameterContext, "context");

    private readonly TranslatorContext context;
    private readonly bool tagsEnabled;
    private readonly TaggingBehavior taggingBehavior;

    private bool isAlreadyTagged;

    internal TranslatorState State { get; private set; } = new(TranslatorState.InitState) {
      NonVisitableExpressions = new()
    };

    protected override Expression VisitConstant(ConstantExpression c) =>
      c.Value is IQueryable rootPoint
        ? VisitSequence(rootPoint.Expression)
        : base.VisitConstant(c);

    protected override Expression VisitQueryableMethod(MethodCallExpression mc, QueryableMethodKind methodKind)
    {
      var mcArguments = mc.Arguments;
      var argsCount = mcArguments.Count;
      using (CreateScope(new TranslatorState(State))) {
        switch (methodKind) {
          case QueryableMethodKind.Cast:
            return VisitCast(mcArguments[0], mc.Method.GetGenericArguments()[0],
              mcArguments[0].Type.GetGenericArguments()[0]);
          case QueryableMethodKind.AsQueryable:
            return VisitAsQueryable(mcArguments[0]);
          case QueryableMethodKind.ElementAt:
            return VisitElementAt(mcArguments[0], mcArguments[1], context.IsRoot(mc), mc.Method.ReturnType, false);
          case QueryableMethodKind.ElementAtOrDefault:
            return VisitElementAt(mcArguments[0], mcArguments[1], context.IsRoot(mc), mc.Method.ReturnType, true);
          case QueryableMethodKind.Except:
          case QueryableMethodKind.Intersect:
          case QueryableMethodKind.Concat:
          case QueryableMethodKind.Union:
            using (CreateScope(new TranslatorState(State) { BuildingProjection = false })) {
              return VisitSetOperations(mcArguments[0], mcArguments[1], methodKind, mc.Method.GetGenericArguments()[0]);
            }
          case QueryableMethodKind.All:
            if (argsCount == 2) {
              return VisitAll(mcArguments[0], mcArguments[1].StripQuotes(), context.IsRoot(mc));
            }

            break;
          case QueryableMethodKind.OfType:
            var source = mcArguments[0];
            var targetType = mc.Method.GetGenericArguments()[0];
            var sourceType = source.Type;
            if (sourceType.IsGenericType) {
              return VisitOfType(source, targetType, sourceType.GetGenericArguments()[0]);
            }
            else {
              var asQueryable = sourceType.GetGenericInterface(WellKnownInterfaces.QueryableOfT);
              if (asQueryable != null) {
                return VisitOfType(source, targetType, asQueryable.GetGenericArguments()[0]);
              }
              throw new NotSupportedException();
            }
          case QueryableMethodKind.Any:
            if (argsCount == 1) {
              return VisitAny(mcArguments[0], null, context.IsRoot(mc));
            }

            if (argsCount == 2) {
              return VisitAny(mcArguments[0], mcArguments[1].StripQuotes(), context.IsRoot(mc));
            }

            break;
          case QueryableMethodKind.Contains:
            if (argsCount == 2) {
              return VisitContains(mcArguments[0], mcArguments[1], context.IsRoot(mc));
            }

            break;
          case QueryableMethodKind.Distinct:
            if (argsCount == 1) {
              return VisitDistinct(mcArguments[0]);
            }

            break;
          case QueryableMethodKind.DistinctBy:
            throw new NotSupportedException(Strings.ExUnsupportedDistinctBy);
          case QueryableMethodKind.First:
          case QueryableMethodKind.FirstOrDefault:
          case QueryableMethodKind.Single:
          case QueryableMethodKind.SingleOrDefault:
            if (argsCount == 1) {
              return VisitFirstSingle(mcArguments[0], null, mc.Method, context.IsRoot(mc));
            }

            if (argsCount == 2) {
              var predicate = (mcArguments[1].StripQuotes());
              return VisitFirstSingle(mcArguments[0], predicate, mc.Method, context.IsRoot(mc));
            }

            break;
          case QueryableMethodKind.GroupBy:
            using (CreateScope(new TranslatorState(State) { BuildingProjection = false })) {
              var groupBy = QueryParser.ParseGroupBy(mc);
              return VisitGroupBy(mc.Method.ReturnType,
                groupBy.Source,
                groupBy.KeySelector,
                groupBy.ElementSelector,
                groupBy.ResultSelector);
            }
          case QueryableMethodKind.GroupJoin:
            using (CreateScope(new TranslatorState(State) { BuildingProjection = false })) {
              return VisitGroupJoin(mcArguments[0],
                mcArguments[1],
                mcArguments[2].StripQuotes(),
                mcArguments[3].StripQuotes(),
                mcArguments[4].StripQuotes(),
                argsCount > 5 ? mcArguments[5] : null,
                mc);
            }
          case QueryableMethodKind.Join:
            using (CreateScope(new TranslatorState(State) { BuildingProjection = false })) {
              return VisitJoin(mcArguments[0],
                mcArguments[1],
                mcArguments[2].StripQuotes(),
                mcArguments[3].StripQuotes(),
                mcArguments[4].StripQuotes(),
                false,
                mc);
            }
#if NET10_0_OR_GREATER
          case QueryableMethodKind.LeftJoin:
            return VisitLeftJoin(mc);
#endif
          case QueryableMethodKind.OrderBy:
          case QueryableMethodKind.OrderByDescending:
            using (CreateScope(new TranslatorState(State) { BuildingProjection = false })) {
              return VisitSort(mc);
            }
          case QueryableMethodKind.Select:
            return VisitSelect(mcArguments[0], mcArguments[1].StripQuotes());
          case QueryableMethodKind.SelectMany:
            if (argsCount == 2) {
              return VisitSelectMany(mcArguments[0],
                mcArguments[1].StripQuotes(),
                null,
                mc);
            }

            if (argsCount == 3) {
              return VisitSelectMany(mcArguments[0],
                mcArguments[1].StripQuotes(),
                mcArguments[2].StripQuotes(),
                mc);
            }

            break;
          case QueryableMethodKind.LongCount:
          case QueryableMethodKind.Count:
          case QueryableMethodKind.Max:
          case QueryableMethodKind.Min:
          case QueryableMethodKind.Sum:
          case QueryableMethodKind.Average:
            if (argsCount == 1) {
              return VisitAggregate(mcArguments[0], mc.Method, null, context.IsRoot(mc), mc);
            }

            if (argsCount == 2) {
              return VisitAggregate(mcArguments[0], mc.Method, mcArguments[1].StripQuotes(), context.IsRoot(mc), mc);
            }

            break;
          case QueryableMethodKind.Skip:
            if (argsCount == 2) {
              return VisitSkip(mcArguments[0], mcArguments[1]);
            }

            break;
          case QueryableMethodKind.Take:
            if (argsCount == 2) {
              return VisitTake(mcArguments[0], mcArguments[1]);
            }

            break;
          case QueryableMethodKind.ThenBy:
          case QueryableMethodKind.ThenByDescending:
            using (CreateScope(new TranslatorState(State) { BuildingProjection = false })) {
              return VisitSort(mc);
            }
          case QueryableMethodKind.Where:
            using (CreateScope(new TranslatorState(State) { BuildingProjection = false })) {
              return VisitWhere(mcArguments[0], mcArguments[1].StripQuotes());
            }
          case QueryableMethodKind.AsEnumerable
            or QueryableMethodKind.ToArray
            or QueryableMethodKind.ToList
            or QueryableMethodKind.Aggregate
            or QueryableMethodKind.Last
            or QueryableMethodKind.LastOrDefault
            or QueryableMethodKind.Reverse
            or QueryableMethodKind.SequenceEqual
            or QueryableMethodKind.DefaultIfEmpty
            or QueryableMethodKind.SkipWhile
            or QueryableMethodKind.TakeWhile:
            break;
          default:
            throw new ArgumentOutOfRangeException(nameof(methodKind));
        }
      }

      throw new NotSupportedException(string.Format(Strings.ExLinqTranslatorDoesNotSupportMethodX, mc, methodKind));
    }

    private Expression VisitAsQueryable(Expression source) => VisitSequence(source);

    private Expression VisitLeftJoin(MethodCallExpression mc)
    {
      var mcArguments = mc.Arguments;
      return VisitJoin(mcArguments[0],
        mcArguments[1],
        mcArguments[2].StripQuotes(),
        mcArguments[3].StripQuotes(),
        mcArguments[4].StripQuotes(),
        true,
        mc);
    }

    private Expression VisitLock(MethodCallExpression expression)
    {
      var source = expression.Arguments[0];
      var lockMode = (LockMode) ((ConstantExpression) expression.Arguments[1]).Value;
      var lockBehavior = (LockBehavior) ((ConstantExpression) expression.Arguments[2]).Value;
      var visitedSource = (ProjectionExpression) Visit(source);
      var newDataSource = visitedSource.ItemProjector.DataSource.Lock(lockMode, lockBehavior);
      var newItemProjector = new ItemProjectorExpression(
        visitedSource.ItemProjector.Item, newDataSource, visitedSource.ItemProjector.Context);
      var projectionExpression = visitedSource.ApplyItemProjector(newItemProjector);
      return projectionExpression;
    }

    private Expression VisitTag(MethodCallExpression expression)
    {
      var source = expression.Arguments[0];
      bool needToTag = tagsEnabled && (taggingBehavior == TaggingBehavior.Default || !isAlreadyTagged);
      isAlreadyTagged = true;

      var tag = (string) ((ConstantExpression) expression.Arguments[1]).Value;
      var visitedSourceRaw = Visit(source);

      ProjectionExpression visitedSource;
      if (visitedSourceRaw.IsEntitySetExpression()) {
        var entitySetExpression = (EntitySetExpression) visitedSourceRaw;
        var entitySetQuery = QueryHelper.CreateEntitySetQuery(
          source is MemberExpression { Expression: { } } memberExpression
          && memberExpression.Expression is var memberExpressionExpression
          && context.Model.Types.Contains(memberExpressionExpression.Type)
            ? memberExpressionExpression
            : (Expression) entitySetExpression.Owner,
          entitySetExpression.Field,
          context.Domain
        );
        visitedSource = (ProjectionExpression) Visit(entitySetQuery);
      }
      else {
        visitedSource = (ProjectionExpression) visitedSourceRaw;
      }

      var newDataSource = needToTag
        ? visitedSource.ItemProjector.DataSource.Tag(tag)
        : visitedSource.ItemProjector.DataSource;
      var newItemProjector = new ItemProjectorExpression(
        visitedSource.ItemProjector.Item, newDataSource, visitedSource.ItemProjector.Context);
      var projectionExpression = visitedSource.ApplyItemProjector(newItemProjector);
      return projectionExpression;
    }

    private Expression VisitWithIndexHint(MethodCallExpression expression)
    {
      var source = expression.Arguments[0];
      var visitedSourceRaw = Visit(source);

      ProjectionExpression visitedSource;
      if (visitedSourceRaw.IsEntitySetExpression()) {
        var entitySetExpression = (EntitySetExpression) visitedSourceRaw;
        var entitySetQuery = QueryHelper.CreateEntitySetQuery(
          source is MemberExpression { Expression: { } } memberExpression
          && memberExpression.Expression is var memberExpressionExpression
          && context.Model.Types.Contains(memberExpressionExpression.Type)
            ? memberExpressionExpression
            : (Expression) entitySetExpression.Owner,
          entitySetExpression.Field,
          context.Domain
        );

        visitedSource = (ProjectionExpression) Visit(entitySetQuery);
      }
      else {
        visitedSource = (ProjectionExpression) visitedSourceRaw;
      }

      var elementType = expression.Method.GetGenericArguments().Last();
      if (!context.Model.Types.TryGetValue(elementType, out var type)
          && !(QueryHelper.TryGetSequenceElementType(elementType, out var sequenceElementType)
               && context.Model.Types.TryGetValue(sequenceElementType, out type))) {
        throw new InvalidOperationException(string.Format(Strings.ExTypeNotFoundInModel, elementType.FullName));
      }

      var indexName = (string) ((ConstantExpression) expression.Arguments[1]).Value;
      var indexInfo = type.Indexes
        .Find(IndexAttributes.Real)
        .FirstOrDefault(i => i.MappingName.Equals(indexName, StringComparison.OrdinalIgnoreCase));

      if (indexInfo == null) {
        return visitedSource;
      }

      var newDataSource = visitedSource.ItemProjector.DataSource.IndexHint(indexInfo);

      var newItemProjector = new ItemProjectorExpression(
        visitedSource.ItemProjector.Item, newDataSource, visitedSource.ItemProjector.Context);
      var projectionExpression = new ProjectionExpression(
        visitedSource.Type,
        newItemProjector,
        visitedSource.TupleParameterBindings,
        visitedSource.ResultAccessMethod);
      return projectionExpression;
    }

    /// <exception cref="NotSupportedException">OfType supports only 'Entity' conversion.</exception>
    private ProjectionExpression VisitOfType(Expression source, Type targetType, Type sourceType)
    {
      if (!WellKnownOrmInterfaces.Entity.IsAssignableFrom(sourceType)) {
        throw new NotSupportedException(Strings.ExOfTypeSupportsOnlyEntityConversion);
      }
      if (!WellKnownOrmInterfaces.Entity.IsAssignableFrom(targetType) || !context.Model.Types.Contains(targetType)) {
        throw new NotSupportedException(Strings.ExOfTypeSupportsOnlyEntityConversion);
      }

      var visitedSource = VisitSequence(source);
      if (targetType == sourceType) {
        return visitedSource;
      }

      var targetTypeInfo = context.Model.Types[targetType];

      ColNum currentIndex = 0;
      var indexes = new List<ColNum>(targetTypeInfo.Indexes.PrimaryIndex.Columns.Count);
      foreach (var indexColumn in targetTypeInfo.Indexes.PrimaryIndex.Columns) {
        if (targetTypeInfo.Columns.Contains(indexColumn)) {
          indexes.Add(currentIndex);
        }
        currentIndex++;
      }

      CompilableProvider recordSet = targetTypeInfo.Indexes.PrimaryIndex.GetQuery().Alias(context.GetNextAlias()).Select(indexes);
      var keySegment = visitedSource.ItemProjector.GetColumns(ColumnExtractionModes.TreatEntityAsKey);
      var keyPairs = keySegment
        .Select((leftIndex, rightIndex) => (leftIndex, (ColNum)rightIndex))
        .ToArray();

      var dataSource = visitedSource.ItemProjector.DataSource;
      var offset = dataSource.Header.Columns.Count;
      recordSet = recordSet.Alias(context.GetNextAlias());
      recordSet = dataSource.Join(recordSet, keyPairs);

      var entityExpression = EntityExpression.Create(targetTypeInfo, offset, false);
      var itemProjectorExpression = new ItemProjectorExpression(entityExpression, recordSet, context);
      return new ProjectionExpression(sourceType, itemProjectorExpression, visitedSource.TupleParameterBindings);
    }

    /// <exception cref="InvalidCastException">Unable to cast item.</exception>
    private ProjectionExpression VisitCast(Expression source, Type targetType, Type sourceType)
    {
      if (!targetType.IsAssignableFrom(sourceType)) {
        throw new InvalidCastException(string.Format(Strings.ExUnableToCastItemOfTypeXToY, sourceType, targetType));
      }

      var visitedSource = VisitSequence(source);
      var itemProjector = visitedSource.ItemProjector.EnsureEntityIsJoined();
      var projection = visitedSource.ApplyItemProjector(itemProjector);
      if (targetType == sourceType) {
        return projection;
      }

      var sourceEntity = (EntityExpression) projection.ItemProjector.Item.StripMarkers().StripCasts();
      var recordSet = projection.ItemProjector.DataSource;
      var targetTypeInfo = context.Model.Types[targetType];
      var sourceTypeInfo = context.Model.Types[sourceType];
      var map = Enumerable.Repeat((ColNum)(-1), recordSet.Header.Columns.Count).ToArray();
      ColNum targetFieldIndex = 0;
      var targetFields = targetTypeInfo.Fields.Where(f => f.IsPrimitive);
      foreach (var targetField in targetFields) {
        var sourceFieldInfo = targetType.IsInterface && sourceType.IsClass
          ? sourceTypeInfo.FieldMap[targetField]
          : sourceTypeInfo.Fields[targetField.Name];
        var sourceField = sourceEntity.Fields.Single(f => f.Name == sourceFieldInfo.Name);
        var sourceFieldIndex = sourceField.Mapping.Offset;
        var sourceFieldLength = sourceField.Mapping.Length;
        if (map[sourceFieldIndex] != -1) {
          throw new InvalidOperationException(string.Format(Strings.ExUnableToCastXToYAttemptToOverrideExistingFieldMap, sourceType, targetType));
        }
        map[sourceFieldIndex] = targetFieldIndex++;
      }

      var targetEntity = EntityExpression.Create(targetTypeInfo, 0, false);
      Expression expression;
      using (new RemapScope()) {
        using var columnMap = new ColumnMap(map);
        expression = targetEntity.Remap(columnMap, new Dictionary<Expression, Expression>());
      }

      var replacer = new ExtendedExpressionReplacer(e => e == sourceEntity ? expression : null);
      var targetItem = replacer.Replace(projection.ItemProjector.Item);
      var targetItemProjector = new ItemProjectorExpression(targetItem, recordSet, context);
      var targetProjectionType = WellKnownInterfaces.QueryableOfT.CachedMakeGenericType(targetType);
      return new ProjectionExpression(targetProjectionType, targetItemProjector, projection.TupleParameterBindings,
        projection.ResultAccessMethod);
      //      if (targetType.IsSubclassOf(sourceType)) {
      //        var joinedIndex = context.Model.Types[targetType].Indexes.PrimaryIndex;
      //        var joinedRs = IndexProvider.Get(joinedIndex).Result.Alias(context.GetNextAlias());
      //        offset = recordSet.Header.Columns.Count;
      //        var keySegment = visitedSource.ItemProjector.GetColumns(ColumnExtractionModes.TreatEntityAsKey);
      //        var keyPairs = keySegment
      //          .Select((leftIndex, rightIndex) => (leftIndex, rightIndex))
      //          .ToArray();
      //        recordSet = recordSet.Join(joinedRs, JoinAlgorithm.Default, keyPairs);
      //      }
      //      var entityExpression = EntityExpression.Create(context.Model.Types[targetType], offset, false);
      //      entityExpression.Remap()
      //      var itemProjectorExpression = new ItemProjectorExpression(entityExpression, recordSet, context);
      //      return new ProjectionExpression(sourceType, itemProjectorExpression, visitedSource.TupleParameterBindings);
    }


    private Expression VisitContains(Expression source, Expression match, bool isRoot)
    {
      var isLocalCollection = source.IsLocalCollection(context);
      if (isLocalCollection) {
        match = Visit(match);
      }

      var matchedElementType = match.Type;
      var sequenceElementType = QueryHelper.GetSequenceElementType(source.Type);
      if (sequenceElementType != matchedElementType) {
        if (sequenceElementType.IsAssignableFrom(matchedElementType)) {
          // Collection<Parent>.Contains(child)
          match = Expression.TypeAs(match, sequenceElementType);
        }
        else {
          // Collection<Child>.Contains(parent)
          if (!isRoot && !isLocalCollection) {
            QueryHelper.TryAddConvarianceCast(ref source, match.Type);
          }
        }
      }

      var p = Expression.Parameter(match.Type, "p");
      var le = FastExpression.Lambda(Expression.Equal(p, match), p);

      if (isRoot) {
        return VisitRootExists(source, le, false);
      }

      if (source.IsQuery() || source.IsLocalCollection(context)) {
        return VisitExists(source, le, false);
      }

      throw new NotSupportedException(Strings.ExContainsMethodIsOnlySupportedForRootExpressionsOrSubqueries);
    }

    private Expression VisitAll(Expression source, LambdaExpression predicate, bool isRoot)
    {
      predicate = FastExpression.Lambda(Expression.Not(predicate.Body), predicate.Parameters[0]);

      if (isRoot) {
        return VisitRootExists(source, predicate, true);
      }

      if (source.IsQuery() || source.IsLocalCollection(context)) {
        return VisitExists(source, predicate, true);
      }

      throw new NotSupportedException(Strings.ExAllMethodIsOnlySupportedForRootExpressionsOrSubqueries);
    }

    private Expression VisitAny(Expression source, LambdaExpression predicate, bool isRoot)
    {
      if (isRoot) {
        return VisitRootExists(source, predicate, false);
      }

      if (source.IsQuery() || source.IsLocalCollection(context)) {
        return VisitExists(source, predicate, false);
      }

      throw new NotSupportedException(Strings.ExAnyMethodIsOnlySupportedForRootExpressionsOrSubqueries);
    }

    private Expression VisitFirstSingle(Expression source, LambdaExpression predicate, MethodInfo method, bool isRoot)
    {
      var markerType = MarkerType.None;
      var applySequenceType = ApplySequenceType.All;

      ProjectionExpression projection;
      using (CreateScope(new TranslatorState(State) {
        RequestCalculateExpressions = State.RequestCalculateExpressions || !isRoot && context.ProviderInfo.SupportedTypes.Contains(method.ReturnType)
      })) {
        projection = predicate != null ? VisitWhere(source, predicate) : VisitSequence(source);
      }

      CompilableProvider rightDataSource = null;
      switch (method.Name) {
        case Reflection.WellKnown.Queryable.First:
          applySequenceType = ApplySequenceType.First;
          markerType = MarkerType.First;
          rightDataSource = projection.ItemProjector.DataSource.Take(1);
          break;
        case Reflection.WellKnown.Queryable.FirstOrDefault:
          applySequenceType = ApplySequenceType.FirstOrDefault;
          markerType = MarkerType.First | MarkerType.Default;
          rightDataSource = projection.ItemProjector.DataSource.Take(1);
          break;
        case Reflection.WellKnown.Queryable.Single:
          applySequenceType = ApplySequenceType.Single;
          markerType = MarkerType.Single;
          rightDataSource = projection.ItemProjector.DataSource.Take(2);
          break;
        case Reflection.WellKnown.Queryable.SingleOrDefault:
          applySequenceType = ApplySequenceType.SingleOrDefault;
          markerType = MarkerType.Single | MarkerType.Default;
          rightDataSource = projection.ItemProjector.DataSource.Take(2);
          break;
      }

      var resultType = ResultAccessMethodMap[method.Name];
      if (isRoot) {
        var itemProjector = new ItemProjectorExpression(projection.ItemProjector.Item, rightDataSource, context);
        return new ProjectionExpression(
          method.ReturnType,
          itemProjector,
          projection.TupleParameterBindings,
          resultType);
      }

      var lambdaParameter = State.Parameters[0];
      var oldResult = context.Bindings[lambdaParameter];
      var applyParameter = context.GetApplyParameter(oldResult);

      var leftDataSource = oldResult.ItemProjector.DataSource;
      var columnIndex = leftDataSource.Header.Length;
      var dataSource = leftDataSource.Apply(applyParameter, rightDataSource.Alias(context.GetNextAlias()),
        !State.BuildingProjection, applySequenceType, JoinType.LeftOuter);
      var rightItemProjector = projection.ItemProjector.Remap(dataSource, columnIndex);
      var result = new ProjectionExpression(oldResult.Type, oldResult.ItemProjector.Remap(dataSource, 0),
        oldResult.TupleParameterBindings);
      context.Bindings.ReplaceBound(lambdaParameter, result);

      return new MarkerExpression(rightItemProjector.Item, markerType);
    }


    private Expression VisitElementAt(Expression source, Expression index, bool isRoot, Type returnType,
      bool allowDefault)
    {
      if (compiledQueryScope != null
        && index.NodeType == ExpressionType.Constant
        && index.Type == WellKnownTypes.Int32) {
        var errorString = allowDefault
          ? Strings.ExElementAtOrDefaultNotSupportedInCompiledQueries
          : Strings.ExElementAtNotSupportedInCompiledQueries;
        throw new InvalidOperationException(string.Format(errorString, ((ConstantExpression) index).Value));
      }

      var projection = VisitSequence(source);
      Func<ParameterContext, int> compiledParameter;
      if (index.NodeType == ExpressionType.Quote) {
        index = index.StripQuotes();
      }

      CompilableProvider rs;
      if (index.Type == typeof(Func<int>)) {
        Expression<Func<ParameterContext, int>> elementAtIndex;
        ParameterExpression contextParameter;
        if (compiledQueryScope == null) {
          var indexLambda = (Expression<Func<int>>) index;
          contextParameter = ParameterContextContextParameters[0];
          elementAtIndex = FastExpression.Lambda<Func<ParameterContext, int>>(indexLambda.Body, ParameterContextContextParameters);
        }
        else {
          var replacer = compiledQueryScope.QueryParameterReplacer;
          var newIndex = (Expression<Func<int>>) replacer.Replace(index);
          elementAtIndex = ParameterAccessorFactory.CreateAccessorExpression<int>(newIndex.Body);
          contextParameter = elementAtIndex.Parameters[0];
        }

        compiledParameter = elementAtIndex.CachingCompile();
        var skipComparison = Expression.LessThan(elementAtIndex.Body, Expr.Constant(0));
        var condition = Expression.Condition(skipComparison, Expr.Constant(0), Expr.Constant(1));
        var takeParameter = FastExpression.Lambda<Func<ParameterContext, int>>(condition, contextParameter);
        rs = projection.ItemProjector.DataSource.Skip(compiledParameter).Take(takeParameter.CachingCompile());
      }
      else {
        if ((int) ((ConstantExpression) index).Value < 0) {
          if (allowDefault) {
            rs = projection.ItemProjector.DataSource.Take(0);
          }
          else {
            throw new ArgumentOutOfRangeException(nameof(index), index,
              Strings.ExElementAtIndexMustBeGreaterOrEqualToZero);
          }
        }
        else {
          var parameter = ParameterAccessorFactory.CreateAccessorExpression<int>(index);
          compiledParameter = parameter.CachingCompile();
          rs = projection.ItemProjector.DataSource.Skip(compiledParameter).Take(1);
        }
      }

      var resultType = allowDefault ? ResultAccessMethod.FirstOrDefault : ResultAccessMethod.First;
      if (isRoot) {
        var itemProjector = new ItemProjectorExpression(projection.ItemProjector.Item, rs, context);
        return new ProjectionExpression(
          returnType,
          itemProjector,
          projection.TupleParameterBindings,
          resultType);
      }

      var lambdaParameter = State.Parameters[0];
      var oldResult = context.Bindings[lambdaParameter];
      var applyParameter = context.GetApplyParameter(oldResult);

      var leftDataSource = oldResult.ItemProjector.DataSource;
      var columnIndex = leftDataSource.Header.Length;
      var dataSource = leftDataSource.Apply(applyParameter, rs.Alias(context.GetNextAlias()), !State.BuildingProjection,
        ApplySequenceType.All, JoinType.LeftOuter);
      var rightItemProjector = projection.ItemProjector.Remap(dataSource, columnIndex);
      var result = new ProjectionExpression(oldResult.Type, oldResult.ItemProjector.Remap(dataSource, 0),
        oldResult.TupleParameterBindings);
      context.Bindings.ReplaceBound(lambdaParameter, result);

      return new MarkerExpression(rightItemProjector.Item, MarkerType.None);
    }


    private ProjectionExpression VisitTake(Expression source, Expression take)
    {
      if (compiledQueryScope != null
        && take.NodeType == ExpressionType.Constant
        && take.Type == WellKnownTypes.Int32) {
        throw new InvalidOperationException(
          string.Format(Strings.ExTakeNotSupportedInCompiledQueries, ((ConstantExpression) take).Value));
      }

      var projection = VisitSequence(source);
      Func<ParameterContext, int> compiledParameter;
      if (take.NodeType == ExpressionType.Quote) {
        take = take.StripQuotes();
      }

      if (take.Type == typeof(Func<int>)) {
        if (compiledQueryScope == null) {
          var takeLambda = (Expression<Func<int>>) take;
          var newTakeLambda = FastExpression.Lambda<Func<ParameterContext, int>>(takeLambda.Body, ParameterContextContextParameters);
          compiledParameter = newTakeLambda.CachingCompile();
        }
        else {
          var replacer = compiledQueryScope.QueryParameterReplacer;
          var newTake = (Expression<Func<int>>) replacer.Replace(take);
          var takeParameterAccessor = ParameterAccessorFactory.CreateAccessorExpression<int>(newTake.Body);
          compiledParameter = takeParameterAccessor.CachingCompile();
        }
      }
      else {
        var parameter = ParameterAccessorFactory.CreateAccessorExpression<int>(take);
        compiledParameter = parameter.CachingCompile();
      }

      var rs = projection.ItemProjector.DataSource.Take(compiledParameter);
      var itemProjector = new ItemProjectorExpression(projection.ItemProjector.Item, rs, context);
      return new ProjectionExpression(projection.Type, itemProjector, projection.TupleParameterBindings);
    }

    private ProjectionExpression VisitSkip(Expression source, Expression skip)
    {
      if (compiledQueryScope != null
        && skip.NodeType == ExpressionType.Constant
        && skip.Type == WellKnownTypes.Int32) {
        throw new InvalidOperationException(string.Format(Strings.ExSkipNotSupportedInCompiledQueries,
          ((ConstantExpression) skip).Value));
      }

      var projection = VisitSequence(source);
      Func<ParameterContext, int> compiledParameter;
      if (skip.NodeType == ExpressionType.Quote) {
        skip = skip.StripQuotes();
      }

      if (skip.Type == typeof(Func<int>)) {
        if (compiledQueryScope == null) {
          var contextParameter = Expression.Parameter(WellKnownOrmTypes.ParameterContext, "context");
          var skipLambda = (Expression<Func<int>>) skip;
          var newSkipLambda = FastExpression.Lambda<Func<ParameterContext, int>>(skipLambda.Body, contextParameter);
          compiledParameter = newSkipLambda.CachingCompile();
        }
        else {
          var replacer = compiledQueryScope.QueryParameterReplacer;
          var newSkip = (Expression<Func<int>>) replacer.Replace(skip);
          var skipParameterAccessor = ParameterAccessorFactory.CreateAccessorExpression<int>(newSkip.Body);
          compiledParameter = skipParameterAccessor.CachingCompile();
        }
      }
      else {
        var parameter = ParameterAccessorFactory.CreateAccessorExpression<int>(skip);
        compiledParameter = parameter.CachingCompile();
      }

      var rs = projection.ItemProjector.DataSource.Skip(compiledParameter);
      var itemProjector = new ItemProjectorExpression(projection.ItemProjector.Item, rs, context);
      return new ProjectionExpression(projection.Type, itemProjector, projection.TupleParameterBindings);
    }

    private ProjectionExpression VisitDistinct(Expression expression)
    {
      ProjectionExpression result;
      using (CreateScope(new TranslatorState(State) { RequestCalculateExpressionsOnce = true })) {
        result = VisitSequence(expression);
      }

      var itemProjector = result.ItemProjector.RemoveOwner();
      var columnIndexes = itemProjector.GetColumns(ColumnExtractionModes.KeepSegment);
      var rs = itemProjector.DataSource
        .Select(columnIndexes)
        .Distinct();
      using var columnMap = new ColumnMap(columnIndexes);
      itemProjector = itemProjector.Remap(rs, columnMap);
      return new ProjectionExpression(result.Type, itemProjector, result.TupleParameterBindings);
    }

    private Expression VisitAggregate(Expression source, MethodInfo method, LambdaExpression argument, bool isRoot,
      MethodCallExpression expressionPart)
    {
      var aggregateType = ExtractAggregateType(expressionPart);

      var origin = VisitAggregateSource(ref source, argument, ref aggregateType, expressionPart);
      var originProjection = origin.Item1;
      var originColumnIndex = origin.Item2;

      var aggregateDescriptor = new AggregateColumnDescriptor(
        context.GetNextColumnAlias(), originColumnIndex, aggregateType);
      var originDataSource = originProjection.ItemProjector.DataSource;
      var resultDataSource = originDataSource.Aggregate(null, [aggregateDescriptor]);

      // Some aggregate method change type of the column
      // We should take this into account when translating them
      // Types could be promoted to their nullable equivalent (i.e. double -> double?)
      // or promoted to wider types (i.e. single -> double)

      var resultType = method.ReturnType;
      var columnType = resultDataSource.Header.TupleDescriptor[0];
      var resultIsNullable = resultType.IsNullable();
      var convertResultColumn = resultIsNullable
         ? resultType.StripNullable() != columnType
         : resultType != columnType;
      ;
      if (!convertResultColumn) {
        // Adjust column type so we always use nullable of T instead of T
        columnType = resultType;
      }

      if (isRoot) {
        Expression projectorBody = ColumnExpression.Create(columnType, 0);
        if (convertResultColumn) {
          projectorBody = Expression.Convert(projectorBody, resultType);
        }

        var itemProjector = new ItemProjectorExpression(projectorBody, resultDataSource, context, aggregateType);
        return new ProjectionExpression(
          resultType,
          itemProjector,
          originProjection.TupleParameterBindings,
          resultIsNullable ? ResultAccessMethod.FirstOrDefault : ResultAccessMethod.First);
      }

      // Optimization. Use grouping AggregateProvider.

      if (source is ParameterExpression groupingParameter) {
        var groupingProjection = context.Bindings[groupingParameter];
        if (groupingProjection.ItemProjector.DataSource is AggregateProvider groupingDataSource
          && groupingProjection.ItemProjector.Item.StripMarkers().IsGroupingExpression()) {
          var groupingFilterParameter = context.GetApplyParameter(groupingDataSource);
          var commonOriginDataSource = ChooseSourceForAggregate(groupingDataSource.Source,
            SubqueryFilterRemover.Process(originDataSource, groupingFilterParameter),
            ref aggregateDescriptor);
          if (commonOriginDataSource != null) {
            var aggregateDescriptors = groupingDataSource.AggregateColumns
              .Select(static c => c.Descriptor)
              .Append(aggregateDescriptor)
              .ToArray();

            resultDataSource = new AggregateProvider(
              commonOriginDataSource,
              groupingDataSource.GroupColumnIndexes,
              (IReadOnlyList<AggregateColumnDescriptor>) aggregateDescriptors);
            var optimizedItemProjector = groupingProjection.ItemProjector.Remap(resultDataSource, 0);
            groupingProjection = groupingProjection.ApplyItemProjector(optimizedItemProjector);
            context.Bindings.ReplaceBound(groupingParameter, groupingProjection);
            var isSubqueryParameter = State.OuterParameters.Contains(groupingParameter);
            if (isSubqueryParameter) {
              var newApplyParameter = context.GetApplyParameter(resultDataSource);
              foreach (var innerParameter in State.Parameters) {
                var projectionExpression = context.Bindings[innerParameter];
                var newProjectionExpression = projectionExpression.ApplyItemProjector(projectionExpression.ItemProjector.RewriteApplyParameter(groupingFilterParameter, newApplyParameter));
                context.Bindings.ReplaceBound(innerParameter, newProjectionExpression);
              }
            }

            var resultColumn = ColumnExpression.Create(columnType, (ColNum) (resultDataSource.Header.Length - 1));
            if (isSubqueryParameter) {
              resultColumn = resultColumn.BindParameter(groupingParameter);
            }
            return convertResultColumn ? Expression.Convert(resultColumn, resultType) : (Expression) resultColumn;
          }
        }
      }

      var result = AddSubqueryColumn(columnType, resultDataSource);
      if (convertResultColumn) {
        return Expression.Convert(result, resultType);
      }
      return result;
    }

    private CompilableProvider ChooseSourceForAggregate(CompilableProvider left, CompilableProvider right,
      ref AggregateColumnDescriptor aggregateDescriptor)
    {
      // Choose best available RSE provider when folding aggregate subqueries.
      // Currently we support 3 scenarios:
      // 1) Both origins (for main part and for subquery) are the same provider -> that provider is used.
      // 2) One of the providers is Calculate upon other provider -> Calculate provider is used.
      // 3) Both providers are Calculate and they share a common source -> New combining calculate provider is created

      if (left == right) {
        return left;
      }

      if (left.Type == ProviderType.Calculate && left.Sources[0] == right) {
        return left;
      }

      if (right.Type == ProviderType.Calculate && right.Sources[0] == left) {
        return right;
      }

      if (left.Type == ProviderType.Calculate && right.Type == ProviderType.Calculate
        && left.Sources[0] == right.Sources[0]) {
        var source = (CompilableProvider) left.Sources[0];
        var leftCalculateProvider = (CalculateProvider) left;
        var rightCalculateProvider = (CalculateProvider) right;
        var calculatedColumns = leftCalculateProvider.CalculatedColumns
          .Concat(rightCalculateProvider.CalculatedColumns)
          .Select(c => new CalculatedColumnDescriptor(c.Name, c.Type, c.Expression));
        if (aggregateDescriptor.SourceIndex >= source.Header.Length) {
          aggregateDescriptor = new AggregateColumnDescriptor(
            aggregateDescriptor.Name,
            (ColNum) (aggregateDescriptor.SourceIndex + leftCalculateProvider.CalculatedColumns.Length),
            aggregateDescriptor.AggregateType);
        }

        return source.Calculate(true, calculatedColumns.ToArray());
      }

      // No provider matches our criteria -> don't fold aggregate providers.
      return null;
    }

    private (ProjectionExpression, ColNum) VisitAggregateSource(ref Expression source, LambdaExpression aggregateParameter,
      ref AggregateType aggregateType, Expression visitedExpression)
    {
      // Process any selectors or filters specified via parameter to aggregating method.
      // Substitutions applied:
      //   source.Where(f1)...Where(fn)[.Count(f)]   -> source.Count(f1 AND ... AND fn [AND f])
      //     (peels Where chains so the rewrite below can see the grouping parameter)
      //   source.Count(filter)   -> source.Select(filter ? 1 : 0).Sum()
      //     (only for a grouping-parameter source; enables aggregate fusion)
      //   source.Where(f1)...Where(fn).Sum/Min/Max/Avg(selector)
      //     -> source.Sum/Min/Max/Avg(x => (f1(x) AND ... AND fn(x)) ? selector(x) : else)
      //     where `else` is 0 for a non-nullable Sum selector (preserves the
      //     LINQ "empty set = 0" contract) and NULL otherwise (SQL
      //     Sum/Min/Max/Avg ignore NULLs). Fires only for a grouping-parameter
      //     source; enables aggregate fusion with the parent GROUP BY.
      //   source.Count(filter)   -> source.Where(filter).Count()
      //   source.Sum(selector)   -> source.Select(selector).Sum()
      // If parameterless method is called this method simply processes source.
      // Returns source projection and the column index to aggregate over;
      // source and aggregateType are updated when the Where-peel / Count->Sum
      // rewrites are applied so the caller sees the post-rewrite shape.

      ProjectionExpression sourceProjection;
      ColNum aggregatedColumnIndex;

      // Unified Where-peel + grouping-aggregate fusion. Builds a single
      // predicate lambda (`fusionPredicate`) from any peeled Where chain plus,
      // for Count, the call's own predicate. When the peeled source is a
      // fusable grouping parameter the aggregate is rewritten to fuse with
      // the parent GROUP BY:
      //
      //   Count(p)            -> Sum(x => p(x) ? 1 : 0)
      //   Where(p).Sum(s)     -> Sum(x => p(x) ? s(x) : 0 | NULL)
      //   Where(p).Min/Max/Avg(s) -> Min/Max/Avg(x => p(x) ? s(x) : NULL)
      //
      // In the non-fusable case the peeled Where chain is collapsed into a
      // single predicate passed to VisitWhere, yielding one FilterProvider
      // with an AndAlso-tree body instead of stacked FilterProviders. SQL
      // translation produces the same WHERE clause either way; this just
      // saves the RSE pipeline a few redundant nodes.
      var fusionPredicate = PeelWhereChain(ref source, out var innermostWhereMethod);
      var fusionSelector = aggregateParameter;
      if (aggregateType == AggregateType.Count) {
        // Count's own predicate participates as part of the fusion predicate,
        // not as a selector — the selector for Count-as-Sum is the constant 1.
        fusionPredicate = CombinePredicates(fusionPredicate, aggregateParameter);
        fusionSelector = null;
      }

      if (fusionPredicate != null && IsFusableGroupingSource(source)) {
        var fusedType = aggregateType == AggregateType.Count ? AggregateType.Sum : aggregateType;
        aggregateParameter = BuildFusedAggregateSelector(fusedType, fusionPredicate, fusionSelector);
        aggregateType = fusedType;
      }
      else if (aggregateType == AggregateType.Count) {
        // Non-fusable Count: source.Where(f1)...Where(fn).Count([p]) becomes
        // one VisitWhere(source, f1 AND ... AND fn [AND p]) + Count(*).
        aggregatedColumnIndex = 0;
        sourceProjection = fusionPredicate != null
          ? VisitWhere(source, fusionPredicate) : VisitSequence(source);
        return (sourceProjection, aggregatedColumnIndex);
      }
      else if (fusionPredicate != null) {
        // Non-fusable Sum/Min/Max/Avg with peeled Where(s): rebuild source as
        // a single Where(source, fusionPredicate) call so the primary
        // aggregate-selector path below sees one FilterProvider instead of
        // stacked ones. Equivalent SQL in either form (both emit
        // WHERE f1 AND ... AND fn on the same SELECT); this just keeps the
        // RSE tree smaller and consistent with the non-fusable Count path.
        //
        // Reuses the innermost peeled Where's MethodInfo so we preserve the
        // original Queryable.Where/Enumerable.Where choice and exact generic
        // arg — hard-coding Queryable.Where<T_predicate> can type-mismatch
        // the source when the original chain widened via IEnumerable<T>
        // covariance (source is IEnumerable<Tinner> but predicate's param is
        // a wider T). Quote the lambda only when the method expects an
        // Expression<Func<>> (Queryable.Where); Enumerable.Where (used on
        // IGrouping/IEnumerable sources) takes a raw Func<> directly.
        var whereParamType = innermostWhereMethod.GetParameters()[1].ParameterType;
        var predicateArg = typeof(Expression).IsAssignableFrom(whereParamType)
          ? (Expression) Expression.Quote(fusionPredicate)
          : fusionPredicate;
        source = Expression.Call(innermostWhereMethod, source, predicateArg);
      }

      IReadOnlyList<ColNum> columnList = null;
      sourceProjection = VisitSequence(source);
      if (aggregateParameter == null) {
        if (sourceProjection.ItemProjector.IsPrimitive) {
          columnList = sourceProjection.ItemProjector.GetColumns(ColumnExtractionModes.TreatEntityAsKey);
        }
        else {
          var lambdaType = sourceProjection.ItemProjector.Item.Type;
          EnsureAggregateIsPossible(lambdaType, aggregateType, visitedExpression);
          var paramExpression = Expression.Parameter(lambdaType, "arg");
          aggregateParameter = FastExpression.Lambda(paramExpression, paramExpression);
        }
      }

      if (aggregateParameter != null) {
        using (context.Bindings.Add(aggregateParameter.Parameters[0], sourceProjection))
        using (CreateScope(new TranslatorState(State) { CalculateExpressions = true })) {
          var result = (ItemProjectorExpression) VisitLambda(aggregateParameter);
          if (!result.IsPrimitive) {
            throw new NotSupportedException(
              string.Format(Strings.ExAggregatesForNonPrimitiveTypesAreNotSupported, visitedExpression));
          }

          columnList = result.GetColumns(ColumnExtractionModes.TreatEntityAsKey);
          sourceProjection = context.Bindings[aggregateParameter.Parameters[0]];
        }
      }

      if (columnList.Count != 1) {
        throw new NotSupportedException(
          string.Format(Strings.ExAggregatesForNonPrimitiveTypesAreNotSupported, visitedExpression));
      }

      aggregatedColumnIndex = columnList[0];
      return (sourceProjection, aggregatedColumnIndex);
    }

    /// <summary>
    /// Walks <c>Where</c> calls (<see cref="Queryable"/> or
    /// <see cref="Enumerable"/>) off <paramref name="source"/> and combines
    /// their predicates with <c>AndAlso</c> into a single lambda. Advances
    /// <paramref name="source"/> past each consumed call; leaves it untouched
    /// when no <c>Where</c> is found.
    /// </summary>
    /// <param name="innermostWhereMethod">
    /// The <see cref="MethodInfo"/> of the innermost (last-peeled) <c>Where</c>
    /// call, or <see langword="null"/> when nothing was peeled. The caller
    /// can reuse it to rebuild a single <c>Where</c> node of the correct
    /// flavour (Queryable vs. Enumerable) and generic argument matching the
    /// peeled source's element type.
    /// </param>
    /// <returns>
    /// The combined predicate, or <see langword="null"/> when no <c>Where</c>
    /// call was peeled.
    /// </returns>
    /// <remarks>
    /// Every peeled predicate is rebased onto the innermost predicate's
    /// parameter. In a well-formed LINQ <c>Where</c> chain the generic
    /// argument <c>T</c> can only grow wider towards the outer calls
    /// (via <see cref="IEnumerable{T}"/> covariance — <c>IQueryable{T}</c>
    /// is invariant so widening happens only on the Enumerable boundary),
    /// which makes the innermost parameter the narrowest type across the
    /// chain. A subtype has every member of all its supertypes, so rebasing
    /// every outer body onto it preserves the member accesses inside. The
    /// reverse (rebasing onto an outer/wider parameter) would produce
    /// member-access expressions that reference members not declared on
    /// the rebased parameter's static type and fail downstream translation
    /// with "property not defined for type …".
    /// </remarks>
    private static LambdaExpression PeelWhereChain(ref Expression source, out MethodInfo innermostWhereMethod)
    {
      // Collect outer-to-inner so we can pick the innermost predicate's
      // parameter (narrowest type) to rebase everyone onto. source is
      // advanced in place; an indexed-Where bail or non-Where node leaves
      // it pointing at the unconsumed remainder of the chain.
      List<LambdaExpression> peeled = null;
      innermostWhereMethod = null;
      while (source is MethodCallExpression whereCall
        && GetQueryableMethod(whereCall) == QueryableMethodKind.Where
        && whereCall.Arguments.Count == 2) {
        var predicate = whereCall.Arguments[1].StripQuotes();
        // Queryable/Enumerable both expose Where(src, Func<T,bool>) and the
        // indexed Where(src, Func<T,int,bool>) under the same
        // QueryableMethodKind. Only the 1-parameter overload is safe to
        // AND-combine: the indexed variant binds the element's position in
        // the *current* sequence, so collapsing it into another Where would
        // change the index semantics. Stop peeling and let the caller hand
        // the remaining chain to the normal VisitWhere path.
        if (predicate.Parameters.Count != 1) {
          break;
        }
        (peeled ??= new List<LambdaExpression>()).Add(predicate);
        innermostWhereMethod = whereCall.Method;
        source = whereCall.Arguments[0];
      }

      if (peeled == null) {
        return null;
      }

      var param = peeled[^1].Parameters[0];

      // Build (p_inner AND p_next AND ... AND p_outer) so short-circuit
      // evaluation matches the original nested Where order. peeled[^1] is
      // already typed against param, so only outer predicates need rebasing.
      var body = peeled[^1].Body;
      for (var i = peeled.Count - 2; i >= 0; i--) {
        var pred = peeled[i];
        var rebased = ReferenceEquals(pred.Parameters[0], param)
          ? pred.Body
          : ExpressionReplacer.Replace(pred.Body, pred.Parameters[0], param);
        body = Expression.AndAlso(body, rebased);
      }
      return FastExpression.Lambda(body, param);
    }

    /// <summary>
    /// Combines two predicates with <c>AndAlso</c>, rebasing
    /// <paramref name="extra"/> onto <paramref name="primary"/>'s parameter.
    /// Returns whichever input is non-null when the other is, or
    /// <see langword="null"/> when both are.
    /// </summary>
    private static LambdaExpression CombinePredicates(LambdaExpression primary, LambdaExpression extra)
    {
      if (extra == null) {
        return primary;
      }
      if (primary == null) {
        return extra;
      }
      var param = primary.Parameters[0];
      var rebased = ExpressionReplacer.Replace(extra.Body, extra.Parameters[0], param);
      return FastExpression.Lambda(Expression.AndAlso(rebased, primary.Body), param);
    }

    /// <summary>
    /// True when <paramref name="source"/> is a parameter bound to a grouping
    /// projection whose data source is a bare <see cref="AggregateProvider"/> —
    /// the shape produced by <c>GroupBy</c> on a scalar/tuple key. A caller
    /// recognising this shape may fuse an additional aggregate into that
    /// provider's aggregate columns instead of emitting a per-group
    /// correlated subquery.
    /// </summary>
    private bool IsFusableGroupingSource(Expression source)
    {
      return source is ParameterExpression groupingParameter
        && context.Bindings.TryGetValue(groupingParameter, out var groupingProjection)
        && groupingProjection.ItemProjector.DataSource is AggregateProvider
        && groupingProjection.ItemProjector.Item.StripMarkers().IsGroupingExpression();
    }

    /// <summary>
    /// Builds a <c>x =&gt; predicate(x) ? selector(x) : else</c> lambda used to
    /// fuse a filtered aggregate into the parent GROUP BY. When
    /// <paramref name="selector"/> is <see langword="null"/> the selector is
    /// the constant <c>1</c> (Count-as-Sum rewrite). The ELSE value is
    /// <c>0</c> for a non-nullable <see cref="AggregateType.Sum"/> selector —
    /// preserves the LINQ "empty set = 0" contract; substituting NULL would
    /// leak through as a nullable aggregate result — and <c>NULL</c>
    /// otherwise (SQL Sum/Min/Max/Avg ignore NULLs, and LINQ's empty-set
    /// semantics for Min/Max/Avg/nullable-Sum also yield NULL).
    /// </summary>
    private static LambdaExpression BuildFusedAggregateSelector(
      AggregateType targetType, LambdaExpression predicate, LambdaExpression selector)
    {
      var param = predicate.Parameters[0];
      var selectorBody = selector == null
        ? (Expression) Expression.Constant(1)
        : ExpressionReplacer.Replace(selector.Body, selector.Parameters[0], param);

      var selectorType = selectorBody.Type;
      Type caseType;
      Expression elseValue;
      if (targetType == AggregateType.Sum && selectorType.IsValueType && !selectorType.IsNullable()) {
        caseType = selectorType;
        elseValue = Expression.Constant(System.Activator.CreateInstance(selectorType), selectorType);
      }
      else {
        caseType = selectorType.IsValueType && !selectorType.IsNullable()
          ? typeof(Nullable<>).MakeGenericType(selectorType)
          : selectorType;
        elseValue = Expression.Constant(null, caseType);
      }

      var thenValue = selectorBody.Type != caseType
        ? (Expression) Expression.Convert(selectorBody, caseType)
        : selectorBody;

      return FastExpression.Lambda(
        Expression.Condition(predicate.Body, thenValue, elseValue), param);
    }

    private static void EnsureAggregateIsPossible(Type type, AggregateType aggregateType, Expression visitedExpression)
    {
      switch (aggregateType) {
        case AggregateType.Count:
          return;
        case AggregateType.Avg:
        case AggregateType.Sum:
          if (!type.IsNumericType()) {
            throw new NotSupportedException(
              string.Format(Strings.ExAggregatesForNonPrimitiveTypesAreNotSupported, visitedExpression));
          }

          return;
        case AggregateType.Min:
        case AggregateType.Max:
          if (type.IsNullable()) {
            type = Nullable.GetUnderlyingType(type);
          }

          if (!WellKnownInterfaces.Comparable.IsAssignableFrom(type)) {
            throw new NotSupportedException(
              string.Format(Strings.ExAggregatesForNonPrimitiveTypesAreNotSupported, visitedExpression));
          }

          return;
      }
    }

    private static AggregateType ExtractAggregateType(MethodCallExpression aggregateCall)
    {
      var methodName = aggregateCall.Method.Name;
      switch (methodName) {
        case Reflection.WellKnown.Queryable.Count:
          return AggregateType.Count;
        case Reflection.WellKnown.Queryable.LongCount:
          return AggregateType.Count;
        case Reflection.WellKnown.Queryable.Min:
          return AggregateType.Min;
        case Reflection.WellKnown.Queryable.Max:
          return AggregateType.Max;
        case Reflection.WellKnown.Queryable.Sum:
          return AggregateType.Sum;
        case Reflection.WellKnown.Queryable.Average:
          return AggregateType.Avg;
        default:
          throw new NotSupportedException(
            string.Format(Strings.ExAggregateMethodXIsNotSupported, aggregateCall, methodName));
      }
    }

    private ProjectionExpression VisitGroupBy(Type returnType, Expression source, LambdaExpression keySelector,
      LambdaExpression elementSelector, LambdaExpression resultSelector)
    {
      var sequence = VisitSequence(source);

      ProjectionExpression groupingSourceProjection;
      context.Bindings.PermanentAdd(keySelector.Parameters[0], sequence);
      using (CreateScope(new TranslatorState(State) { CalculateExpressions = true, GroupingKey = true })) {
        var itemProjector = (ItemProjectorExpression) VisitLambda(keySelector);
        groupingSourceProjection = new ProjectionExpression(
          WellKnownInterfaces.QueryableOfT.CachedMakeGenericType(keySelector.Body.Type),
          itemProjector,
          sequence.TupleParameterBindings);
      }

      // this is new Object.There is no need to do ToArray
      var keyFieldsRaw = groupingSourceProjection.ItemProjector.GetColumnsAndExpressions(
        ColumnExtractionModes.KeepSegment |
        ColumnExtractionModes.TreatEntityAsKey |
        ColumnExtractionModes.KeepTypeId);

      var nullableKeyColumns = (!State.SkipNullableColumnsDetectionInGroupBy)
        ? GetNullableGroupingExpressions(keyFieldsRaw)
        : EmptyIntSet;

      var keyColumns = keyFieldsRaw.Select(pair => pair.Item1).ToArray();
      var keyDataSource = groupingSourceProjection.ItemProjector.DataSource.Aggregate(keyColumns, Array.Empty<AggregateColumnDescriptor>());
      using var columnMap = new ColumnMap(keyColumns);
      var remappedKeyItemProjector = groupingSourceProjection.ItemProjector.RemoveOwner().Remap(keyDataSource, columnMap);

      var groupingProjector = new ItemProjectorExpression(remappedKeyItemProjector.Item, keyDataSource, context);
      var groupingProjection = new ProjectionExpression(groupingSourceProjection.Type, groupingProjector,
        sequence.TupleParameterBindings);

      // subqueryIndex - values of array
      // groupIndex    - indexes of values of array
      var comparisonInfos = keyColumns
        .Select((subqueryIndex, groupIndex) => (
          SubQueryIndex: subqueryIndex,
          GroupIndex: groupIndex,
          Type: keyDataSource.Header.Columns[groupIndex].Type.ToNullable()
        ));
      var applyParameter = context.GetApplyParameter(groupingProjection);
      var tupleParameter = QueryHelper.TupleParameter;

      var filterBody = (nullableKeyColumns.Count == 0)
        ? comparisonInfos.Aggregate(
          (Expression) null,
          (current, comparisonInfo) =>
            MakeBooleanExpression(
              current,
              tupleParameter.MakeTupleAccess(comparisonInfo.Type, comparisonInfo.SubQueryIndex),
              Expression.MakeMemberAccess(Expression.Constant(applyParameter), WellKnownMembers.ApplyParameterValue)
                .MakeTupleAccess(comparisonInfo.Type, comparisonInfo.GroupIndex),
              ExpressionType.Equal,
              ExpressionType.AndAlso))
        : comparisonInfos.Aggregate(
          (Expression) null,
          (current, comparisonInfo) => {
            if (nullableKeyColumns.Contains(comparisonInfo.SubQueryIndex)) {
              var groupingSubqueryConnector = Expression.MakeMemberAccess(Expression.Constant(applyParameter),
                WellKnownMembers.ApplyParameterValue);
              var left = MakeBooleanExpression(
                null,
                tupleParameter.MakeTupleAccess(comparisonInfo.Type, comparisonInfo.SubQueryIndex),
                groupingSubqueryConnector.MakeTupleAccess(comparisonInfo.Type, comparisonInfo.GroupIndex),
                ExpressionType.Equal,
                ExpressionType.AndAlso);

              var right = MakeBooleanExpression(
                null,
                MakeBooleanExpression(
                  null,
                  tupleParameter.MakeTupleAccess(comparisonInfo.Type, comparisonInfo.SubQueryIndex),
                  Expression.Constant(null, comparisonInfo.Type),
                  ExpressionType.Equal,
                  ExpressionType.AndAlso),
                MakeBooleanExpression(
                  null,
                  groupingSubqueryConnector.MakeTupleAccess(comparisonInfo.Type, comparisonInfo.GroupIndex),
                  Expression.Constant(null, comparisonInfo.Type),
                  ExpressionType.Equal,
                  ExpressionType.AndAlso),
                ExpressionType.AndAlso,
                ExpressionType.AndAlso);
              return MakeBooleanExpression(current, left, right, ExpressionType.OrElse, ExpressionType.AndAlso);
            }

            return MakeBooleanExpression(
              current,
              tupleParameter.MakeTupleAccess(comparisonInfo.Type, comparisonInfo.SubQueryIndex),
              Expression.MakeMemberAccess(Expression.Constant(applyParameter), WellKnownMembers.ApplyParameterValue)
                .MakeTupleAccess(comparisonInfo.Type, comparisonInfo.GroupIndex),
              ExpressionType.Equal,
              ExpressionType.AndAlso);
          });

      var filter = FastExpression.Lambda(filterBody, tupleParameter);
      var subqueryProjection = sequence.ApplyItemProjector(new ItemProjectorExpression(
          sequence.ItemProjector.Item,
          groupingSourceProjection.ItemProjector.DataSource.Filter((Expression<Func<Tuple, bool>>) filter),
          context));
      //      var groupingParameter = Expression.Parameter(groupingProjection.ItemProjector.Item.Type, "groupingParameter");
      //      var applyParameter = context.GetApplyParameter(groupingProjection);
      //      using (context.Bindings.Add(groupingParameter, groupingProjection))
      //      using (CreateScope(new TranslatorState(state) { Parameters = state.Parameters.AddOne(groupingParameter).ToArray() })) {
      //        var lambda = FastExpression.Lambda(Expression.Equal(groupingParameter, keySelector.Body), keySelector.Parameters);
      //        subqueryProjection = VisitWhere(VisitSequence(source), lambda);
      //      }

      var keyType = keySelector.Type.GetGenericArguments()[1];
      var elementType = elementSelector == null
        ? keySelector.Parameters[0].Type
        : elementSelector.Type.GetGenericArguments()[1];
      var groupingType = WellKnownInterfaces.GroupingOfTKeyTElement.CachedMakeGenericType(keyType, elementType);

      var realGroupingType =
        resultSelector != null
          ? resultSelector.Parameters[1].Type
          : returnType.GetGenericArguments()[0];

      if (elementSelector != null) {
        subqueryProjection = VisitSelect(subqueryProjection, elementSelector);
      }

      var selectManyInfo = new GroupingExpression.SelectManyGroupingInfo(sequence);
      var groupingParameter = Expression.Parameter(groupingProjection.ItemProjector.Item.Type, "groupingParameter");
      var groupingExpression = new GroupingExpression(realGroupingType, groupingParameter, false, subqueryProjection,
        applyParameter, remappedKeyItemProjector.Item, selectManyInfo);
      var groupingItemProjector =
        new ItemProjectorExpression(groupingExpression, groupingProjector.DataSource, context);
      returnType = resultSelector == null
        ? returnType
        : resultSelector.Parameters[1].Type;
      var resultProjection =
        new ProjectionExpression(returnType, groupingItemProjector, subqueryProjection.TupleParameterBindings);

      if (resultSelector != null) {
        var keyProperty = groupingType.GetProperty(WellKnown.KeyFieldName);
        var convertedParameter = Expression.Convert(resultSelector.Parameters[1], groupingType);
        var keyAccess = Expression.MakeMemberAccess(convertedParameter, keyProperty);
        var rewrittenResultSelectorBody =
          ParameterRewriter.Rewrite(resultSelector.Body, resultSelector.Parameters[0], keyAccess);
        var selectLambda = FastExpression.Lambda(rewrittenResultSelectorBody, resultSelector.Parameters[1]);
        resultProjection = VisitSelect(resultProjection, selectLambda);
      }

      return resultProjection;
    }

    private Expression VisitSort(Expression expression)
    {
      var extractor = new SortExpressionExtractor();
      if (!extractor.Extract(expression)) {
        throw new InvalidOperationException(string.Format(Strings.ExInvalidSortExpressionX, expression));
      }

      ProjectionExpression projection;
      using (CreateScope(new TranslatorState(State) { CalculateExpressions = false })) {
        projection = VisitSequence(extractor.BaseExpression);
      }

      var sortColumns = new DirectionCollection<ColNum>();

      foreach (var item in extractor.SortExpressions) {
        var sortExpression = item.Key;
        var direction = item.Value;
        var sortParameter = sortExpression.Parameters[0];
        using (context.Bindings.Add(sortParameter, projection))
        using (CreateScope(new TranslatorState(State) { ShouldOmitConvertToObject = true, CalculateExpressions = true, OrderingKey = true })) {
          var orderByProjector = (ItemProjectorExpression) VisitLambda(sortExpression);
          var columns = orderByProjector
            .GetColumns(ColumnExtractionModes.TreatEntityAsKey | ColumnExtractionModes.Distinct);
          foreach (var c in columns) {
            if (!sortColumns.ContainsKey(c)) {
              sortColumns.Add(c, direction);
            }
          }

          projection = context.Bindings[sortParameter];
        }
      }

      var dataSource = projection.ItemProjector.DataSource.OrderBy(sortColumns);
      var itemProjector = new ItemProjectorExpression(projection.ItemProjector.Item, dataSource, context);
      return new ProjectionExpression(projection.Type, itemProjector, projection.TupleParameterBindings);
    }

    private ProjectionExpression VisitJoin(Expression outerSource, Expression innerSource, LambdaExpression outerKey,
      LambdaExpression innerKey, LambdaExpression resultSelector, bool isLeftJoin, Expression expressionPart)
    {
      var outerParameter = outerKey.Parameters[0];
      var innerParameter = innerKey.Parameters[0];
      if (innerParameter == outerParameter) {
        throw new NotSupportedException(Strings.ExJoinHasSameInnerAndOuterParameterInstances);
      }

      var outerSequence = VisitSequence(outerSource);
      var innerSequence = VisitSequence(innerSource);
      using (context.Bindings.Add(outerParameter, outerSequence))
      using (context.Bindings.Add(innerParameter, innerSequence)) {
        ItemProjectorExpression outerKeyProjector;
        ItemProjectorExpression innerKeyProjector;
        using (CreateScope(new TranslatorState(State) { CalculateExpressions = true })) {
          outerKeyProjector = (ItemProjectorExpression) VisitLambda(outerKey);
          innerKeyProjector = (ItemProjectorExpression) VisitLambda(innerKey);
        }

        // Default
        var outerColumns =
          ColumnGatherer.GetColumnsAndExpressions(outerKeyProjector.Item, ColumnExtractionModes.TreatEntityAsKey);
        var innerColumns =
          ColumnGatherer.GetColumnsAndExpressions(innerKeyProjector.Item, ColumnExtractionModes.TreatEntityAsKey);

        if (outerColumns.Count != innerColumns.Count) {
          throw new InvalidOperationException(string.Format(Strings.JoinKeysLengthMismatch,
            expressionPart.ToString(true)));
        }

        for (var i = 0; i < outerColumns.Count; i++) {
          var outerColumnKeyExpression = outerColumns[i].Item2 as KeyExpression;
          var innerColumnKeyExpression = innerColumns[i].Item2 as KeyExpression;
          // Check key compatibility
          innerColumnKeyExpression.EnsureKeyExpressionCompatible(outerColumnKeyExpression, expressionPart);
        }

        var keyPairs = outerColumns.Zip(innerColumns, (o, i) => (o.Item1, i.Item1)).ToArray();

        var outer = context.Bindings[outerParameter];
        var inner = context.Bindings[innerParameter];
        var innerAlias = inner.ItemProjector.DataSource.Alias(context.GetNextAlias());
        var recordSet = isLeftJoin
          ? outer.ItemProjector.DataSource.LeftJoin(innerAlias, keyPairs)
          : outer.ItemProjector.DataSource.Join(innerAlias, keyPairs);
        return CombineProjections(outer, inner, recordSet, resultSelector);
      }
    }

    private ProjectionExpression CombineProjections(ProjectionExpression outer, ProjectionExpression inner,
      CompilableProvider recordQuery, LambdaExpression resultSelector)
    {
      var outerDataSource = outer.ItemProjector.DataSource;
      var outerLength = outerDataSource.Header.Length;
      Dictionary<Parameter<Tuple>, Tuple> tupleParameterBindings = new(outer.TupleParameterBindings);
      foreach (var pair in inner.TupleParameterBindings) {
        tupleParameterBindings.TryAdd(pair.Key, pair.Value);
      }
      outer = new ProjectionExpression(outer.Type, outer.ItemProjector.Remap(recordQuery, 0), tupleParameterBindings);
      inner = new ProjectionExpression(inner.Type, inner.ItemProjector.Remap(recordQuery, outerLength), tupleParameterBindings);

      var contextBindings = context.Bindings;
      var resultSelectorParameters = resultSelector.Parameters;
      contextBindings.PermanentAdd(resultSelectorParameters[0], outer);
      contextBindings.PermanentAdd(resultSelectorParameters[1], inner);
      using (contextBindings.LinkParameters(resultSelectorParameters)) {
        return BuildProjection(resultSelector);
      }
    }

    private Expression VisitGroupJoin(Expression outerSource, Expression innerSource, LambdaExpression outerKey,
      LambdaExpression innerKey, LambdaExpression resultSelector, Expression keyComparer, Expression expressionPart)
    {
      if (keyComparer != null) {
        throw new InvalidOperationException(
          string.Format(Strings.ExKeyComparerNotSupportedInGroupJoin, expressionPart));
      }

      var visitedInnerSource = Visit(innerSource);
      var visitedOuterSource = Visit(outerSource);
      var innerItemType = visitedInnerSource.Type.GetGenericArguments()[0];
      var groupingType = WellKnownInterfaces.GroupingOfTKeyTElement.CachedMakeGenericType(innerKey.Type, innerItemType);
      var enumerableType = WellKnownInterfaces.EnumerableOfT.CachedMakeGenericType(innerItemType);
      var groupingResultType = WellKnownInterfaces.QueryableOfT.CachedMakeGenericType(enumerableType);

      ProjectionExpression innerGrouping;
      using (CreateScope(new TranslatorState(State) { SkipNullableColumnsDetectionInGroupBy = true })) {
        innerGrouping = VisitGroupBy(groupingResultType, visitedInnerSource, innerKey, null, null);
      }

      if (innerGrouping.ItemProjector.Item.StripMarkers().IsGroupingExpression()
        && visitedInnerSource is ProjectionExpression innerSourceExpression
        && visitedOuterSource is ProjectionExpression outerSourceExpression) {
        var groupingExpression = (GroupingExpression) innerGrouping.ItemProjector.Item;
        var selectManyInfo = new GroupingExpression.SelectManyGroupingInfo(
          outerSourceExpression,
          innerSourceExpression,
          outerKey, innerKey);
        var newGroupingExpression = new GroupingExpression(
          groupingExpression.Type, groupingExpression.OuterParameter,
          groupingExpression.DefaultIfEmpty, groupingExpression.ProjectionExpression,
          groupingExpression.ApplyParameter, groupingExpression.KeyExpression, selectManyInfo);
        var newGroupingItemProjector = new ItemProjectorExpression(
          newGroupingExpression,
          innerGrouping.ItemProjector.DataSource,
          innerGrouping.ItemProjector.Context);
        innerGrouping = innerGrouping.ApplyItemProjector(newGroupingItemProjector);
      }

      var groupingKeyPropertyInfo = groupingType.GetProperty(WellKnown.KeyFieldName);
      var groupingJoinParameter = Expression.Parameter(enumerableType, "groupingJoinParameter");
      var groupingKeyExpression = Expression.MakeMemberAccess(
        Expression.Convert(groupingJoinParameter, groupingType),
        groupingKeyPropertyInfo);
      var lambda = FastExpression.Lambda(groupingKeyExpression, groupingJoinParameter);
      var joinedResult = VisitJoin(visitedOuterSource, innerGrouping, outerKey, lambda, resultSelector, true,
        expressionPart);
      return joinedResult;
    }

    private ProjectionExpression VisitSelectMany(Expression source, LambdaExpression collectionSelector,
      LambdaExpression resultSelector, Expression expressionPart)
    {
      var outerParameter = collectionSelector.Parameters[0];
      var visitedSource = Visit(source);
      var sequence = VisitSequence(visitedSource);

      var indexBinding = BindingCollection<ParameterExpression, ProjectionExpression>.BindingScope.Empty;
      if (collectionSelector.Parameters.Count == 2) {
        var indexProjection = GetIndexBinding(collectionSelector, ref sequence);
        indexBinding = context.Bindings.Add(collectionSelector.Parameters[1], indexProjection);
      }

      using (indexBinding)
      using (context.Bindings.Add(outerParameter, sequence)) {
        var isOuter = false;
        if (collectionSelector.Body.NodeType == ExpressionType.Call) {
          var call = (MethodCallExpression) collectionSelector.Body;
          if (call.Method.IsGenericMethod) {
            GenericMethodHandle methodInfoHandle = new(call.Method);
            isOuter = methodInfoHandle.IsGenericMethodSpecificationOf(WellKnownMembers.Queryable.DefaultIfEmptyHandle)
              || methodInfoHandle.IsGenericMethodSpecificationOf(WellKnownMembers.Enumerable.DefaultIfEmptyHandle);
            if (isOuter) {
              collectionSelector = FastExpression.Lambda(call.Arguments[0], outerParameter);
            }
          }
        }

        ProjectionExpression innerProjection;
        using (CreateScope(new TranslatorState(State) {
          OuterParameters = State.OuterParameters
            .Concat(State.Parameters)
            .Concat(collectionSelector.Parameters)
            .Append(outerParameter),
          Parameters = Array.Empty<ParameterExpression>(),
          RequestCalculateExpressionsOnce = true
        })) {
          var visitedCollectionSelector = Visit(collectionSelector.Body);

          if (visitedCollectionSelector.StripMarkers().IsGroupingExpression()) {
            var selectManyInfo = ((GroupingExpression) visitedCollectionSelector).SelectManyInfo;
            if (selectManyInfo.GroupByProjection == null) {
              var rewriteSucceeded = SelectManySelectorRewriter.TryRewrite(
                resultSelector,
                resultSelector.Parameters[0],
                selectManyInfo.GroupJoinOuterKeySelector.Parameters[0],
                out var newResultSelector);

              if (rewriteSucceeded) {
                return VisitJoin(
                  selectManyInfo.GroupJoinOuterProjection,
                  selectManyInfo.GroupJoinInnerProjection,
                  selectManyInfo.GroupJoinOuterKeySelector,
                  selectManyInfo.GroupJoinInnerKeySelector,
                  newResultSelector,
                  isOuter,
                  expressionPart);
              }
            }
            else {
              if (resultSelector == null) {
                return selectManyInfo.GroupByProjection;
              }

              throw new NotImplementedException(Strings.ExResultSelectorIsNotSupportedForSelectManyOverGrouping);
            }
          }

          var projection = VisitSequence(visitedCollectionSelector, collectionSelector);
          var innerItemProjector = projection.ItemProjector;
          if (isOuter) {
            innerItemProjector = innerItemProjector.SetDefaultIfEmpty();
          }

          innerProjection = projection.ApplyItemProjector(innerItemProjector);
        }

        var outerProjection = context.Bindings[outerParameter];
        var applyParameter = context.GetApplyParameter(outerProjection);
        var recordSet = outerProjection.ItemProjector.DataSource.Apply(
          applyParameter,
          innerProjection.ItemProjector.DataSource.Alias(context.GetNextAlias()),
          false,
          ApplySequenceType.All,
          isOuter ? JoinType.LeftOuter : JoinType.Inner);

        if (resultSelector == null) {
          var innerParameter =
            Expression.Parameter(SequenceHelper.GetElementType(collectionSelector.Body.Type), "inner");
          resultSelector = FastExpression.Lambda(innerParameter, outerParameter, innerParameter);
        }

        var resultProjection = CombineProjections(outerProjection, innerProjection, recordSet, resultSelector);
        var resultItemProjector = resultProjection.ItemProjector.RemoveOuterParameter();
        resultProjection = resultProjection.ApplyItemProjector(resultItemProjector);
        return resultProjection;
      }
    }

    private ProjectionExpression VisitSelect(Expression expression, LambdaExpression le)
    {
      var sequence = VisitSequence(expression);
      var leParameters = le.Parameters;
      if (leParameters.Count == 2) {
        var indexProjection = GetIndexBinding(le, ref sequence);
        context.Bindings.PermanentAdd(leParameters[1], indexProjection);
      }

      context.Bindings.PermanentAdd(leParameters[0], sequence);
      var calculateExpressions = State.RequestCalculateExpressions || State.RequestCalculateExpressionsOnce;
      using (CreateScope(new TranslatorState(State) {
        CalculateExpressions = calculateExpressions,
        RequestCalculateExpressionsOnce = false
      })) {
        return BuildProjection(le);
      }
    }

    private ProjectionExpression BuildProjection(LambdaExpression le)
    {
      using (CreateScope(new TranslatorState(State) { BuildingProjection = true })) {
        var itemProjector = (ItemProjectorExpression) VisitLambda(le);
        return new ProjectionExpression(
          WellKnownInterfaces.QueryableOfT.CachedMakeGenericType(le.Body.Type),
          itemProjector,
          TranslatedQuery.EmptyTupleParameterBindings);
      }
    }

    private ProjectionExpression VisitWhere(Expression expression, LambdaExpression le)
    {
      var leParameters = le.Parameters;
      var parameter = leParameters[0];
      var visitedSource = VisitSequence(expression);
      var indexBinding = BindingCollection<ParameterExpression, ProjectionExpression>.BindingScope.Empty;
      if (leParameters.Count == 2) {
        var indexProjection = GetIndexBinding(le, ref visitedSource);
        indexBinding = context.Bindings.Add(leParameters[1], indexProjection);
      }

      using (indexBinding)
      using (context.Bindings.Add(parameter, visitedSource))
      using (CreateScope(new TranslatorState(State) { CalculateExpressions = false, CurrentLambda = le })) {
        var predicateExpression = (ItemProjectorExpression) VisitLambda(le);
        var predicate = predicateExpression.ToLambda(context);
        var source = context.Bindings[parameter];
        var recordSet = source.ItemProjector.DataSource.Filter((Expression<Func<Tuple, bool>>) predicate);
        var itemProjector = new ItemProjectorExpression(source.ItemProjector.Item, recordSet, context);
        return new ProjectionExpression(
          expression.Type,
          itemProjector,
          source.TupleParameterBindings);
      }
    }

    private Expression VisitRootExists(Expression source, LambdaExpression predicate, bool notExists)
    {
      var result = predicate == null
        ? VisitSequence(source)
        : VisitWhere(source, predicate);

      var existenceColumn = ColumnExpression.Create(WellKnownTypes.Bool, 0);
      var projectorBody = notExists
        ? Expression.Not(existenceColumn)
        : (Expression) existenceColumn;
      var newRecordSet = result.ItemProjector.DataSource.Existence(context.GetNextColumnAlias());
      var itemProjector = new ItemProjectorExpression(projectorBody, newRecordSet, context);
      return new ProjectionExpression(
        WellKnownTypes.Bool,
        itemProjector,
        result.TupleParameterBindings,
        ResultAccessMethod.Single);
    }

    private Expression VisitExists(Expression source, LambdaExpression predicate, bool notExists)
    {
      if (source.IsLocalCollection(context) && predicate != null && predicate.Body.NodeType == ExpressionType.Equal) {
        return VisitExistsAsInclude(source, predicate, notExists);
      }

      ProjectionExpression subquery;
      using (CreateScope(new TranslatorState(State) { CalculateExpressions = false })) {
        subquery = predicate == null
          ? VisitSequence(source)
          : VisitWhere(source, predicate);
      }

      var recordSet = subquery
        .ItemProjector
        .DataSource
        .Existence(context.GetNextColumnAlias());

      var filter = AddSubqueryColumn(WellKnownTypes.Bool, recordSet);
      if (notExists) {
        filter = Expression.Not(filter);
      }

      return filter;
    }

    private Expression VisitExistsAsInclude(Expression source, LambdaExpression predicate, bool notExists)
    {
      // Translate localCollection.Any(item => item==outer) as outer.In(localCollection)

      var parameter = predicate.Parameters[0];
      ProjectionExpression visitedSource;
      using (CreateScope(new TranslatorState(State) {
        TypeOfEntityStoredInKey = source.IsLocalCollection(context) && IsKeyCollection(source.Type)
              ? LocalCollectionKeyTypeExtractor.Extract((BinaryExpression) predicate.Body)
              : State.TypeOfEntityStoredInKey,
        IncludeAlgorithm = IncludeAlgorithm.Auto
      })) {
        visitedSource = VisitSequence(source);
      }

      var outerParameter = State.Parameters[0];
      using (context.Bindings.Add(parameter, visitedSource))
      using (CreateScope(new TranslatorState(State) { CalculateExpressions = false, CurrentLambda = predicate })) {
        ItemProjectorExpression predicateExpression;
        using (CreateScope(new TranslatorState(State) { IncludeAlgorithm = IncludeAlgorithm.Auto })) {
          predicateExpression = (ItemProjectorExpression) VisitLambda(predicate);
        }

        var predicateLambda = predicateExpression.ToLambda(context);

        var rawProvider = (RawProvider)
          (visitedSource.ItemProjector.DataSource as StoreProvider
            ?? (StoreProvider) ((JoinProvider) visitedSource.ItemProjector.DataSource).Left
          ).Source;

        var filterColumnCount = rawProvider.Header.Length;
        var filteredTuple = context.GetApplyParameter(context.Bindings[outerParameter]);

        var filteredColumns = new ColNum[filterColumnCount];

        // Mapping from filter data column to expression that requires filtering
        using (PooledArray<IncludeFilterMappingGatherer.MappingEntry?> pooledColumnMappings = new(filterColumnCount, true)) {
          var filteredColumnMappings = pooledColumnMappings.Array;
          IncludeFilterMappingGatherer.Gather(predicateLambda.Body, predicateLambda.Parameters[0], filteredTuple, new(filteredColumnMappings, 0, filterColumnCount));

          // Mapping from filter data column to filtered column
          for (var i = 0; i < filterColumnCount; i++) {
            var mapping = filteredColumnMappings[i].Value;
            filteredColumns[i] = mapping.ColumnIndex >= 0
              ? mapping.ColumnIndex
              : AddCalculatedColumn(outerParameter, CreateCalculatedColumnDescriptor(mapping.CalculatedColumn), mapping.CalculatedColumn.Body.Type)
                  .Mapping.Offset;
          }
        }

        var contextBindings = context.Bindings;
        var outerResult = contextBindings[outerParameter];
        var outerResultItemProjector = outerResult.ItemProjector;
        var outerResultItemProjectorDataSource = outerResultItemProjector.DataSource;
        var columnIndex = outerResultItemProjectorDataSource.Header.Length;
        var newDataSource = outerResultItemProjectorDataSource
          .Include(State.IncludeAlgorithm, true, rawProvider.Source, context.GetNextAlias(), filteredColumns);

        var newItemProjector = outerResult.ItemProjector.Remap(newDataSource, 0);
        var newOuterResult = outerResult.ApplyItemProjector(newItemProjector);
        context.Bindings.ReplaceBound(outerParameter, newOuterResult);
        Expression resultExpression = ColumnExpression.Create(WellKnownTypes.Bool, columnIndex);
        return notExists
          ? Expression.Not(resultExpression)
          : resultExpression;
      }
    }

    private Expression VisitIn(MethodCallExpression mc)
    {
      var algorithm = IncludeAlgorithm.Auto;
      Expression source = null;
      Expression match = null;
      var arguments = mc.Arguments;
      switch (arguments.Count) {
        case 2:
          source = arguments[1];
          match = arguments[0];
          if (source.NodeType == ExpressionType.NewArrayInit
              && ((NewArrayExpression) source).Expressions.Count < context.Domain.Configuration.MaxNumberOfConditions) {
            algorithm = IncludeAlgorithm.ComplexCondition;
          }
          break;
        case 3:
          source = arguments[2];
          match = arguments[0];
          algorithm = (IncludeAlgorithm) ExpressionEvaluator.Evaluate(arguments[1]).Value;
          break;
        default:
          Exceptions.InternalError(string.Format(Strings.ExUnknownInSyntax, mc.ToString(true)), OrmLog.Instance);
          break;
      }

      using (CreateScope(new TranslatorState(State) { IncludeAlgorithm = algorithm })) {
        return VisitContains(source, match, false);
      }
    }

    private Expression VisitSetOperations(Expression outerSource, Expression innerSource,
      QueryableMethodKind methodKind, Type elementType)
    {
      ProjectionExpression outer;
      ProjectionExpression inner;

      QueryHelper.TryAddConvarianceCast(ref outerSource, elementType);
      QueryHelper.TryAddConvarianceCast(ref innerSource, elementType);

      using (CreateScope(new TranslatorState(State) {
        JoinLocalCollectionEntity = true,
        CalculateExpressions = true,
        RequestCalculateExpressions = true
      })) {
        outer = VisitSequence(outerSource);
        inner = VisitSequence(innerSource);
      }

      var outerItemProjector = outer.ItemProjector.RemoveOwner();
      var innerItemProjector = inner.ItemProjector.RemoveOwner();
      var outerColumns = outerItemProjector.GetColumns(ColumnExtractionModes.Distinct);
      var innerColumns = innerItemProjector.GetColumns(ColumnExtractionModes.Distinct);
      if (outerColumns.ToHashSet().SetEquals(innerColumns)) {
        Array.Sort(outerColumns);
        Array.Sort(innerColumns);
      }

      var outerRecordSet = ShouldWrapDataSourceWithSelect(outerItemProjector, outerColumns)
        ? outerItemProjector.DataSource.Select(outerColumns)
        : outerItemProjector.DataSource;
      var innerRecordSet = ShouldWrapDataSourceWithSelect(innerItemProjector, innerColumns)
        ? innerItemProjector.DataSource.Select(innerColumns)
        : innerItemProjector.DataSource;

      var recordSet = outerItemProjector.DataSource;
      switch (methodKind) {
        case QueryableMethodKind.Concat:
          recordSet = outerRecordSet.Concat(innerRecordSet);
          break;
        case QueryableMethodKind.Except:
          recordSet = outerRecordSet.Except(innerRecordSet);
          break;
        case QueryableMethodKind.Intersect:
          recordSet = outerRecordSet.Intersect(innerRecordSet);
          break;
        case QueryableMethodKind.Union:
          recordSet = outerRecordSet.Union(innerRecordSet);
          break;
      }

      var tupleParameterBindings = outer.TupleParameterBindings.Union(inner.TupleParameterBindings)
        .ToDictionary(pair => pair.Key, pair => pair.Value);
      using var columnMap = new ColumnMap(outerColumns);
      var itemProjector = outerItemProjector.Remap(recordSet, columnMap);
      return new ProjectionExpression(outer.Type, itemProjector, tupleParameterBindings);
    }

    private bool ShouldWrapDataSourceWithSelect(ItemProjectorExpression expression, IReadOnlyList<ColNum> columns) =>
      expression.DataSource.Type != ProviderType.Select
      || expression.DataSource.Header.Length != columns.Count
      || columns.Select((c, i) => (c, i)).Any(static x => x.c != x.i);

    private Expression AddSubqueryColumn(Type columnType, CompilableProvider subquery)
    {
      if (subquery.Header.Length != 1) {
        throw Exceptions.InternalError(string.Format(Strings.SubqueryXHeaderMustHaveOnlyOneColumn, subquery),
          OrmLog.Instance);
      }

      var lambdaParameter = State.Parameters[0];
      var oldResult = context.Bindings[lambdaParameter];
      var dataSource = oldResult.ItemProjector.DataSource;
      var applyParameter = context.GetApplyParameter(oldResult.ItemProjector.DataSource);
      var columnIndex = dataSource.Header.Length;
      var newRecordSet = dataSource.Apply(
        applyParameter, subquery, !State.BuildingProjection, ApplySequenceType.Single, JoinType.Inner);
      var newItemProjector = oldResult.ItemProjector.Remap(newRecordSet, 0);
      var newResult = new ProjectionExpression(oldResult.Type, newItemProjector, oldResult.TupleParameterBindings);
      context.Bindings.ReplaceBound(lambdaParameter, newResult);
      return ColumnExpression.Create(columnType, columnIndex);
    }

    private ProjectionExpression VisitSequence(Expression sequenceExpression) =>
      VisitSequence(sequenceExpression, sequenceExpression);

    private ProjectionExpression VisitSequence(Expression sequenceExpression, Expression expressionPart)
    {
      var sequence = sequenceExpression.StripCasts();

      if (compiledQueryScope != null && QueryHelper.IsDirectEntitySetQuery(sequence)) {
        throw new NotSupportedException(
          Strings.ExDirectQueryingForEntitySetInCompiledQueriesIsNotSupportedUseQueryEndpointItemsInstead);
      }

      if (WellKnownOrmTypes.EntitySetBase.IsAssignableFrom(sequence.StripMarkers().Type)) {
        if (sequence.NodeType == ExpressionType.MemberAccess) {
          var memberAccess = (MemberExpression) sequence;
          if (memberAccess.Member is PropertyInfo propertyInfo
            && memberAccess.Expression != null
            && context.Model.Types.TryGetValue(memberAccess.Expression.Type, out var ti)) {
            var field = ti
              .Fields[context.Domain.Handlers.NameBuilder.BuildFieldName(propertyInfo)];
            sequenceExpression = QueryHelper.CreateEntitySetQuery(memberAccess.Expression, field, context.Domain);
          }
        }
      }

      if (sequence.IsLocalCollection(context)) {
        var sequenceType = sequence.Type;
        sequenceType = sequenceType.IsGenericType && sequenceType.IsOfGenericType(GenericFuncDefType)
          ? sequenceType.GetGenericArguments()[0]
          : sequenceType;

        var itemType = QueryHelper.GetSequenceElementType(sequenceType);
        return (ProjectionExpression) VisitLocalCollectionSequenceMethod
          .CachedMakeGenericMethodInvoker(itemType)
          .Invoke(this, sequence);
      }

      var visitedExpression = Visit(sequenceExpression).StripCasts();
      ProjectionExpression result = null;

      var strippedMarkersVisitedExpression = visitedExpression.StripMarkers();
      if (strippedMarkersVisitedExpression.IsGroupingExpression() || strippedMarkersVisitedExpression.IsSubqueryExpression()) {
        result = ((SubQueryExpression) visitedExpression).ProjectionExpression;
      }

      if (strippedMarkersVisitedExpression.IsEntitySetExpression()) {
        var entitySetExpression = (EntitySetExpression) visitedExpression;
        var entitySetQuery =
          QueryHelper.CreateEntitySetQuery((Expression) entitySetExpression.Owner, entitySetExpression.Field, context.Domain);
        result = (ProjectionExpression) Visit(entitySetQuery);
      }

      if (strippedMarkersVisitedExpression.IsProjection()) {
        result = (ProjectionExpression) visitedExpression;
      }

      if (result != null) {
        var projectorExpression = result.ItemProjector.EnsureEntityIsJoined();
        if (projectorExpression != result.ItemProjector) {
          result = result.ApplyItemProjector(projectorExpression);
        }
        return result;
      }

      throw new InvalidOperationException(
        string.Format(Strings.ExExpressionXIsNotASequence, expressionPart.ToString(true)));
    }

    private ProjectionExpression VisitLocalCollectionSequence<TItem>(Expression sequence)
    {
      var type = sequence.Type;
      if (type.IsOfGenericType(WellKnownTypes.ReadOnlySpanOfT) || type.IsOfGenericType(WellKnownTypes.SpanOfT)) {
        sequence = Expression.Call(sequence, type.GetMethod("ToArray"));
      }

      return CreateLocalCollectionProjectionExpression<TItem>(ParameterAccessorFactory.CreateAccessorExpression<IEnumerable<TItem>>(
        compiledQueryScope is not null ? compiledQueryScope.QueryParameterReplacer.Replace(sequence) : sequence).CachingCompile(), this, sequence);
    }

    private Expression VisitContainsAny(Expression setA, Expression setB, bool isRoot, Type elementType)
    {
      QueryHelper.TryAddConvarianceCast(ref setA, elementType);
      QueryHelper.TryAddConvarianceCast(ref setB, elementType);

      var setAIsQuery = setA.IsQuery();
      var parameter = Expression.Parameter(elementType, "a");
      var containsMethod = WellKnownMembers.Enumerable.Contains.CachedMakeGenericMethod(elementType);

      if (setAIsQuery) {
        var lambda = FastExpression.Lambda(Expression.Call(containsMethod, setB, parameter), parameter);
        return VisitAny(setA, lambda, isRoot);
      }
      else {
        var lambda = FastExpression.Lambda(Expression.Call(containsMethod, setA, parameter), parameter);
        return VisitAny(setB, lambda, isRoot);
      }
    }

    private Expression VisitContainsAll(Expression setA, Expression setB, bool isRoot, Type elementType)
    {
      QueryHelper.TryAddConvarianceCast(ref setA, elementType);
      QueryHelper.TryAddConvarianceCast(ref setB, elementType);

      var parameter = Expression.Parameter(elementType, "a");
      var containsMethod = WellKnownMembers.Enumerable.Contains.CachedMakeGenericMethod(elementType);

      var lambda = FastExpression.Lambda(Expression.Call(containsMethod, setA, parameter), parameter);
      return VisitAll(setB, lambda, isRoot);
    }

    private Expression VisitContainsNone(Expression setA, Expression setB, bool isRoot, Type elementType)
    {
      QueryHelper.TryAddConvarianceCast(ref setA, elementType);
      QueryHelper.TryAddConvarianceCast(ref setB, elementType);

      var setAIsQuery = setA.IsQuery();
      var parameter = Expression.Parameter(elementType, "a");
      var containsMethod = WellKnownMembers.Enumerable.Contains.CachedMakeGenericMethod(elementType);
      if (setAIsQuery) {
        var lambda = FastExpression.Lambda(Expression.Not(Expression.Call(containsMethod, setB, parameter)), parameter);
        return VisitAll(setA, lambda, isRoot);
      }
      else {
        var lambda = FastExpression.Lambda(Expression.Not(Expression.Call(containsMethod, setA, parameter)), parameter);
        return VisitAll(setB, lambda, isRoot);
      }
    }

    private static IReadOnlySet<int> GetNullableGroupingExpressions(IReadOnlyList<(ColNum, Expression)> keyFieldsRaw)
    {
      var nullableFields = new HashSet<int>();

      foreach (var pair in keyFieldsRaw) {
        var index = pair.Item1;
        var expression = pair.Item2;

        if (expression is FieldExpression fieldExpression && fieldExpression.Field.IsNullable) {
          _ = nullableFields.Add(index);
        }

        if (expression is EntityExpression entityExpression && entityExpression.IsNullable) {
          _ = nullableFields.Add(index);
        }
      }

      return nullableFields;
    }

    private bool IsKeyCollection(Type localCollectionType) =>
      (localCollectionType.IsArray && localCollectionType.GetElementType() == WellKnownOrmTypes.Key)
        || IEnumerableOfKeyType.IsAssignableFrom(localCollectionType)
        || localCollectionType.IsOfGenericType(WellKnownTypes.ReadOnlySpanOfT) && localCollectionType.GetGenericArguments()[0] == WellKnownOrmTypes.Key;

    internal void RestoreState(in TranslatorState previousState) =>
      State = previousState;

    private TranslatorState.TranslatorScope CreateScope(in TranslatorState newState)
    {
      var scope = new TranslatorState.TranslatorScope(this);
      State = newState;
      return scope;
    }

    private TranslatorState.TranslatorScope CreateLambdaScope(LambdaExpression le, bool allowCalculableColumnCombine)
    {
      return CreateScope(new TranslatorState(State) {
        OuterParameters = State.OuterParameters.Concat(State.Parameters),
        Parameters = le.Parameters,
        CurrentLambda = le,
        AllowCalculableColumnCombine = allowCalculableColumnCombine
      });
    }

    private void ModifyStateAllowCalculableColumnCombine(bool b) =>
      State = new TranslatorState(State) { AllowCalculableColumnCombine = b };
  }
}
