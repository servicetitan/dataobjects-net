// Copyright (C) 2009-2020 Xtensive LLC.
// This code is distributed under MIT license terms.
// See the License.txt file in the project root for more information.
// Created by: Alexis Kochetov
// Created:    2009.05.06

using System.Linq.Expressions;
using System.Runtime.InteropServices;
using Xtensive.Core;
using Xtensive.Orm.Rse.Providers;

namespace Xtensive.Orm.Linq.Expressions.Visitors
{
  internal sealed class ColumnGatherer : PersistentExpressionVisitor
  {
    private readonly ColumnExtractionModes columnExtractionModes;
    private readonly List<(ColNum, Expression)> columns = new();
    private SubQueryExpression topSubquery;

    private bool TreatEntityAsKey
    {
      get { return (columnExtractionModes & ColumnExtractionModes.TreatEntityAsKey)!=ColumnExtractionModes.Default; }
    }

    private bool KeepTypeId
    {
      get { return (columnExtractionModes & ColumnExtractionModes.KeepTypeId)!=ColumnExtractionModes.Default; }
    }

    private bool DistinctValues
    {
      get { return (columnExtractionModes & ColumnExtractionModes.Distinct)!=ColumnExtractionModes.Default; }
    }

    private bool OrderedValues
    {
      get { return (columnExtractionModes & ColumnExtractionModes.Ordered)!=ColumnExtractionModes.Default; }
    }

    private bool OmitLazyLoad
    {
      get { return (columnExtractionModes & ColumnExtractionModes.OmitLazyLoad)!=ColumnExtractionModes.Default; }
    }

    public static IReadOnlyList<(ColNum, Expression)> GetColumnsAndExpressions(Expression expression, ColumnExtractionModes columnExtractionModes)
    {
      var gatherer = new ColumnGatherer(columnExtractionModes);
      gatherer.Visit(expression);
      var distinct = gatherer.DistinctValues
        ? gatherer.columns.Distinct()
        : gatherer.columns;
      var ordered = gatherer.OrderedValues
        ? distinct.OrderBy(i => i)
        : distinct;
      return ordered.ToArray();
    }

    public static ColNum[] GetColumns(Expression expression, ColumnExtractionModes columnExtractionModes)
    {
      var gatherer = new ColumnGatherer(columnExtractionModes);
      gatherer.Visit(expression);
      var columns = CollectionsMarshal.AsSpan(gatherer.columns);
      var result = new ColNum[columns.Length];
      for (int i = 0, n = result.Length; i < n; ++i) {
        result[i] = columns[i].Item1;
      }
      if (!gatherer.OrderedValues) {
        return gatherer.DistinctValues ? result.Distinct().ToArray() : result;
      }
      Array.Sort(result);
      if (gatherer.DistinctValues) {
        var n = 0;
        foreach (var column in result) {
          if (n == 0 || column != result[n - 1]) {
            result[n++] = column;
          }
        }
        Array.Resize(ref result, n);
      }
      return result;
    }

    internal protected override MarkerExpression VisitMarker(MarkerExpression expression)
    {
      Visit(expression.Target);
      return expression;
    }

    internal protected override FieldExpression VisitFieldExpression(FieldExpression f)
    {
      ProcessFieldOwner(f);
      AddColumns(f, f.Mapping.GetItems());
      return f;
    }

    internal protected override StructureFieldExpression VisitStructureFieldExpression(StructureFieldExpression s)
    {
      ProcessFieldOwner(s);
      AddColumns(s,
        s.Fields
          .Where(f => f.ExtendedType==ExtendedExpressionType.Field)
          .Select(static f => f.Mapping.Offset));
      return s;
    }

    internal protected override KeyExpression VisitKeyExpression(KeyExpression k)
    {
      AddColumns(k, k.Mapping.GetItems());
      return k;
    }

    internal protected override EntityExpression VisitEntityExpression(EntityExpression e)
    {
      if (TreatEntityAsKey) {
        var keyExpression = (KeyExpression) e.Fields.First(static f => f.ExtendedType==ExtendedExpressionType.Key);
        AddColumns(e, keyExpression.Mapping.GetItems());
        if (KeepTypeId)
          AddColumns(e, e.Fields.First(static f => f.Name==WellKnown.TypeIdFieldName).Mapping.GetItems());
      }
      else {
        AddColumns(e,
          e.Fields
            //.OfType<FieldExpression>()
            .Where(static f => f.ExtendedType == ExtendedExpressionType.Field)
            .Cast<FieldExpression>()
            .Where(f => !(OmitLazyLoad && f.Field.IsLazyLoad))
            .Select(static f => f.Mapping.Offset));
      }
      return e;
    }

    internal protected override EntityFieldExpression VisitEntityFieldExpression(EntityFieldExpression ef)
    {
      var keyExpression = (KeyExpression) ef.Fields.First(static f => f.ExtendedType==ExtendedExpressionType.Key);
      AddColumns(ef, keyExpression.Mapping.GetItems());
      if (!TreatEntityAsKey)
        Visit(ef.Entity);
      return ef;
    }

    internal protected override EntitySetExpression VisitEntitySetExpression(EntitySetExpression es)
    {
      VisitEntityExpression((EntityExpression) es.Owner);
      return es;
    }

    internal protected override ColumnExpression VisitColumnExpression(ColumnExpression c)
    {
      AddColumns(c, c.Mapping.GetItems());
      return c;
    }

    internal protected override StructureExpression VisitStructureExpression(StructureExpression expression)
    {
      AddColumns(expression,
        expression.Fields
          .Where(fieldExpression => fieldExpression.ExtendedType==ExtendedExpressionType.Field)
          .Select(static fieldExpression => fieldExpression.Mapping.Offset));
      return expression;
    }

    internal protected override GroupingExpression VisitGroupingExpression(GroupingExpression expression)
    {
      Visit(expression.KeyExpression);
      VisitSubQueryExpression(expression);
      return expression;
    }

    internal protected override SubQueryExpression VisitSubQueryExpression(SubQueryExpression subQueryExpression)
    {
      bool isTopSubquery = false;

      if (topSubquery==null) {
        isTopSubquery = true;
        topSubquery = subQueryExpression;
      }

      Visit(subQueryExpression.ProjectionExpression.ItemProjector.Item);
      var visitor = new ApplyParameterAccessVisitor(topSubquery.ApplyParameter, (mc, index) => {
        columns.Add((index, mc));
        return mc;
      });
      var providerVisitor = new CompilableProviderVisitor((provider, expression) => visitor.Visit(expression));
      providerVisitor.VisitCompilable(subQueryExpression.ProjectionExpression.ItemProjector.DataSource);

      if (isTopSubquery)
        topSubquery = null;

      return subQueryExpression;
    }

    internal protected override LocalCollectionExpression VisitLocalCollectionExpression(LocalCollectionExpression expression)
    {
      foreach (var field in expression.Fields)
        Visit((Expression) field.Value);
      return expression;
    }

    internal protected override Expression VisitConstructorExpression(ConstructorExpression expression)
    {
      foreach (var binding in expression.Bindings)
        Visit(binding.Value);
      foreach (var argument in expression.ConstructorArguments)
        Visit(argument);
      return base.VisitConstructorExpression(expression);
    }

    private void ProcessFieldOwner(FieldExpression fieldExpression)
    {
      if (TreatEntityAsKey || fieldExpression.Owner==null)
        return;
      var entity = fieldExpression.Owner as EntityExpression;
      var structure = fieldExpression.Owner as StructureFieldExpression;
      while (entity==null && structure!=null) {
        entity = structure.Owner as EntityExpression;
        structure = structure.Owner as StructureFieldExpression;
      }
      if (entity==null)
        throw new InvalidOperationException(String.Format(Strings.ExUnableToResolveOwnerOfFieldExpressionX, fieldExpression));

      AddColumns(fieldExpression,
        entity
          .Key
          .Mapping
          .GetItems()
          .Append(entity
            .Fields
            .Single(field => field.Name==WellKnown.TypeIdFieldName)
            .Mapping
            .Offset));
    }

    private void AddColumns(ParameterizedExpression parameterizedExpression, IEnumerable<ColNum> expressionColumns)
    {
      var isSubqueryParameter = topSubquery!=null && parameterizedExpression.OuterParameter==topSubquery.OuterParameter;
      var isNotParametrized = topSubquery==null && parameterizedExpression.OuterParameter==null;

      if (isSubqueryParameter || isNotParametrized)
        columns.AddRange(expressionColumns.Select(i => (i, (Expression)parameterizedExpression)));
    }

    internal protected override FullTextExpression VisitFullTextExpression(FullTextExpression expression)
    {
      VisitEntityExpression(expression.EntityExpression);
      VisitColumnExpression(expression.RankExpression);
      return expression;
    }

    // Constructors

    private ColumnGatherer(ColumnExtractionModes columnExtractionModes)
    {
      this.columnExtractionModes = columnExtractionModes;
    }
  }
}
