// Copyright (C) 2009-2026 Xtensive LLC.
// This code is distributed under MIT license terms.
// See the License.txt file in the project root for more information.
// Created by: Alexey Gamzov
// Created:    2009.05.06

using System.Linq.Expressions;
using System.Reflection;
using JetBrains.Annotations;
using Xtensive.Core;
using Xtensive.Orm.Internals;
using Xtensive.Orm.Linq;
using Xtensive.Reflection;

namespace Xtensive.Orm
{
  /// <summary>
  /// Extends LINQ methods for <see cref="Xtensive.Orm.Linq"/> queries.
  /// </summary>
  public static partial class QueryableExtensionsEx
  {
    private static class Traits<T>
    {
      public static readonly MethodInfo ExtensionTagMethodInfo = WellKnownMembers.Queryable.ExtensionTag.MakeGenericMethod([typeof(T)]);
    }

    private static class Traits<TOuter, TInner, TKey, TResult>
    {
      public static readonly MethodInfo ExtensionLeftJoinMethodInfo
        = WellKnownMembers.Queryable.ExtensionLeftJoin.MakeGenericMethod([typeof (TOuter), typeof(TInner), typeof(TKey), typeof(TResult)]);
    }

    /// <summary>
    /// Tags query with given <paramref name="tag"/> string
    /// (inserts string as comment in SQL statement) for
    /// further query identification.
    /// </summary>
    /// <typeparam name="TSource">The type of the source element.</typeparam>
    /// <param name="source">The source sequence.</param>
    /// <param name="tag">The unique tag to insert.</param>
    /// <returns>The same sequence, but with "comment" applied to query.</returns>
    public static IQueryable<TSource> Tag<TSource>(this IQueryable<TSource> source, string tag)
    {
      ArgumentNullException.ThrowIfNull(source);
      ArgumentNullException.ThrowIfNull(tag);

      // the check is faster, like 100x faster than cached type, the less overhead - the better
      if (source.Provider.GetType() != typeof(Orm.Linq.QueryProvider)) {
        var errorMessage = Strings.ExTagDoesNotSupportQueryProviderOfTypeX;
        throw new NotSupportedException(string.Format(errorMessage, source.Provider.GetType()));
      }

      var expression = Expression.Call(Traits<TSource>.ExtensionTagMethodInfo, source.Expression, Expression.Constant(tag));
      return source.Provider.CreateQuery<TSource>(expression);
    }

    /// <summary>
    /// Tags query with given <paramref name="tag"/> string
    /// (inserts string as comment in SQL statement) for
    /// further query identification.
    /// </summary>
    /// <param name="source">The source sequence.</param>
    /// <param name="tag">The unique tag to insert.</param>
    /// <returns>The same sequence, but with "comment" applied to query.</returns>
    public static IQueryable Tag(this IQueryable source, string tag)
    {
      ArgumentNullException.ThrowIfNull(source);
      ArgumentNullException.ThrowIfNull(tag);

      // the check is faster, like 100x faster than cached type, the less overhead - the better
      if (source.Provider.GetType() != typeof(Orm.Linq.QueryProvider)) {
        var errorMessage = Strings.ExTagDoesNotSupportQueryProviderOfTypeX;
        throw new NotSupportedException(string.Format(errorMessage, source.Provider.GetType()));
      }

      var genericMethod = WellKnownMembers.Queryable.ExtensionTag.CachedMakeGenericMethod(source.ElementType);
      var expression = Expression.Call(genericMethod, source.Expression, Expression.Constant(tag));
      return source.Provider.CreateQuery(expression);
    }
    
    /// <summary>
    /// Add index hint to query with given <paramref name="indexName"/> string
    /// </summary>
    /// <typeparam name="TSource">The type of the source element.</typeparam>
    /// <typeparam name="TEntity">The type of the entity to try to apply index to</typeparam>
    /// <param name="source">The source sequence.</param>
    /// <param name="indexName">The index name</param>
    /// <returns>The same sequence, but with index hint applied to query.</returns>
    public static IQueryable<TSource> WithIndexHint<TSource, TEntity>(this IQueryable<TSource> source, string indexName)
    {
      ArgumentNullException.ThrowIfNull(source);
      ArgumentNullException.ThrowIfNull(indexName);

      var providerType = source.Provider.GetType();
      if (providerType != WellKnownOrmTypes.QueryProvider) {
        var errorMessage = Strings.ExWithIndexHintDoesNotSupportQueryProviderOfTypeX;
        throw new NotSupportedException(string.Format(errorMessage, providerType));
      }

      var genericMethod = WellKnownMembers.Queryable.ExtensionWithIndexHint.CachedMakeGenericMethod(typeof(TSource), typeof(TEntity));
      var expression = Expression.Call(genericMethod, source.Expression, Expression.Constant(indexName));
      return source.Provider.CreateQuery<TSource>(expression);
    }  
    
    /// <summary>
    /// Add index hint to query with given <paramref name="indexName"/> string
    /// </summary>
    /// <typeparam name="TSource">The type of the source element.</typeparam>
    /// <param name="source">The source sequence.</param>
    /// <param name="indexName">The index name</param>
    /// <returns>The same sequence, but with index hint applied to query.</returns>
    public static IQueryable<TSource> WithIndexHint<TSource>(this IQueryable<TSource> source, string indexName) => source.WithIndexHint<TSource, TSource>(indexName);

    /// <summary>
    /// Add index hint to query with given <paramref name="indexName"/> string
    /// </summary>
    /// <param name="source">The source sequence.</param>
    /// <param name="indexName">The index name</param>
    /// <returns>The same sequence, but with index hint applied to query.</returns>
    public static IQueryable WithIndexHint(this IQueryable source, string indexName)
    {
      ArgumentNullException.ThrowIfNull(source);
      ArgumentNullException.ThrowIfNull(indexName);

      var providerType = source.Provider.GetType();
      if (providerType != WellKnownOrmTypes.QueryProvider) {
        var errorMessage = Strings.ExWithIndexHintDoesNotSupportQueryProviderOfTypeX;
        throw new NotSupportedException(string.Format(errorMessage, providerType));
      }

      var genericMethod = WellKnownMembers.Queryable.ExtensionWithIndexHint.CachedMakeGenericMethod(source.ElementType, source.ElementType);
      var expression = Expression.Call(genericMethod, source.Expression, Expression.Constant(indexName));
      return source.Provider.CreateQuery(expression);
    } 

    /// <summary>
    /// Returns the number of elements in <paramref name="source"/> sequence.
    /// </summary>
    /// <param name="source">The source sequence.</param>
    public static int Count([InstantHandle] this IQueryable source)
    {
      ArgumentNullException.ThrowIfNull(source);
      return (int) source.Provider.Execute(
        Expression.Call(
          WellKnownTypes.Queryable, nameof(Queryable.Count),
          new[] {source.ElementType}, source.Expression));
    }

    private static class TakeTraits<TSource>
    {
      public static readonly MethodInfo Method = WellKnownMembers.Queryable.ExtensionTake.CachedMakeGenericMethod(typeof(TSource));
    }

    /// <summary>
    /// Version of <see cref="Queryable.Take{TSource}(IQueryable{TSource}, int)"/>, where <paramref name="count"/>
    /// is specified as <see cref="Expression"/>.
    /// </summary>
    /// <typeparam name="TSource">The type of the source element.</typeparam>
    /// <param name="source">The source sequence.</param>
    /// <param name="count">The count of items to take.</param>
    /// <returns>The same result as its original version.</returns>
    public static IQueryable<TSource> Take<TSource>(this IQueryable<TSource> source, Expression<Func<int>> count)
    {
      ArgumentNullException.ThrowIfNull(source);
      ArgumentNullException.ThrowIfNull(count);

      // the check is faster, like 100x faster than cached type, the less overhead - the better
      if (source.Provider.GetType() != typeof(Orm.Linq.QueryProvider)) {
        var errorMessage = Strings.ExTakeDoesNotSupportQueryProviderOfTypeX;
        throw new NotSupportedException(string.Format(errorMessage, source.Provider.GetType()));
      }

      var expression = Expression.Call(TakeTraits<TSource>.Method, source.Expression, count);
      return source.Provider.CreateQuery<TSource>(expression);
    }

    private static class SkipTraits<TSource>
    {
      public static readonly MethodInfo Method = WellKnownMembers.Queryable.ExtensionSkip.CachedMakeGenericMethod(typeof(TSource));
    }

    /// <summary>
    /// Version of <see cref="Queryable.Skip{TSource}"/>, where <paramref name="count"/> is specified as
    /// <see cref="Expression"/>.
    /// </summary>
    /// <typeparam name="TSource">The type of the source element.</typeparam>
    /// <param name="source">The source sequence.</param>
    /// <param name="count">The count of items to skip.</param>
    /// <returns>The same result as its original version.</returns>
    public static IQueryable<TSource> Skip<TSource>(this IQueryable<TSource> source, Expression<Func<int>> count)
    {
      ArgumentNullException.ThrowIfNull(source);
      ArgumentNullException.ThrowIfNull(count);

      // the check is faster, like 100x faster than cached type, the less overhead - the better
      if (source.Provider.GetType() != typeof(Orm.Linq.QueryProvider)) {
        var errorMessage = Strings.ExSkipDoesNotSupportQueryProviderOfTypeX;
        throw new NotSupportedException(string.Format(errorMessage, source.Provider.GetType()));
      }

      var expression = Expression.Call(SkipTraits<TSource>.Method, source.Expression, count);
      return source.Provider.CreateQuery<TSource>(expression);
    }

    private static class ElementAtTraits<TSource>
    {
      public static readonly MethodInfo Method = WellKnownMembers.Queryable.ExtensionElementAt.CachedMakeGenericMethod(typeof(TSource));
    }

    /// <summary>
    /// Version of <see cref="Queryable.ElementAt{TSource}(IQueryable{TSource}, int)"/>, where <paramref name="index"/>
    /// is specified as <see cref="Expression"/>.
    /// </summary>
    /// <typeparam name="TSource">The type of the source element.</typeparam>
    /// <param name="source">The source sequence.</param>
    /// <param name="index">The index of element to take.</param>
    /// <returns>The same result as its original version.</returns>
    public static TSource ElementAt<TSource>(this IQueryable<TSource> source, Expression<Func<int>> index)
    {
      ArgumentNullException.ThrowIfNull(source);
      ArgumentNullException.ThrowIfNull(index);

      // the check is faster, like 100x faster than cached type, the less overhead - the better
      if (source.Provider.GetType() != typeof(Orm.Linq.QueryProvider)) {
        var errorMessage = Strings.ExElementAtDoesNotSupportQueryProviderOfTypeX;
        throw new NotSupportedException(string.Format(errorMessage, source.Provider.GetType()));
      }

      var expression = Expression.Call(ElementAtTraits<TSource>.Method, source.Expression, index);
      return source.Provider.Execute<TSource>(expression);
    }

    private static class ElementAtOrDefaultTraits<TSource>
    {
      public static readonly MethodInfo Method = WellKnownMembers.Queryable.ExtensionElementAtOrDefault.CachedMakeGenericMethod(typeof(TSource));
    }

    /// <summary>
    /// Version of <see cref="Queryable.ElementAtOrDefault{TSource}(IQueryable{TSource}, int)"/>, where <paramref name="index"/>
    /// is specified as <see cref="Expression"/>.
    /// </summary>
    /// <typeparam name="TSource">The type of the source element.</typeparam>
    /// <param name="source">The source sequence.</param>
    /// <param name="index">The index of element to take.</param>
    /// <returns>The same result as its original version.</returns>
    public static TSource ElementAtOrDefault<TSource>(this IQueryable<TSource> source, Expression<Func<int>> index)
    {
      ArgumentNullException.ThrowIfNull(source);
      ArgumentNullException.ThrowIfNull(index);

      // the check is faster, like 100x faster than cached type, the less overhead - the better
      if (source.Provider.GetType() != typeof(Orm.Linq.QueryProvider)) {
        var errorMessage = Strings.ExElementAtOrDefaultDoesNotSupportQueryProviderOfTypeX;
        throw new NotSupportedException(string.Format(errorMessage, source.Provider.GetType()));
      }

      var expression = Expression.Call(ElementAtOrDefaultTraits<TSource>.Method, source.Expression, index);
      return source.Provider.Execute<TSource>(expression);
    }

    private static class LockTraits<TSource>
    {
      public static readonly MethodInfo Method = WellKnownMembers.Queryable.ExtensionLock.CachedMakeGenericMethod(typeof(TSource));
    }

    /// <summary>
    /// Applies locks to the specified source queryable.
    /// </summary>
    /// <typeparam name="TSource">The type of the source element.</typeparam>
    /// <param name="source">The source sequence.</param>
    /// <param name="lockMode">The lock mode.</param>
    /// <param name="lockBehavior">The lock behavior.</param>
    /// <returns>The same sequence, but with "apply lock" hint.</returns>
    public static IQueryable<TSource> Lock<TSource>(this IQueryable<TSource> source, LockMode lockMode, LockBehavior lockBehavior)
    {
      ArgumentNullException.ThrowIfNull(source);

      // the check is faster, like 100x faster than cached type, the less overhead - the better
      if (source.Provider.GetType() != typeof(Orm.Linq.QueryProvider)) {
        var errorMessage = Strings.ExLockDoesNotSupportQueryProviderOfTypeX;
        throw new NotSupportedException(string.Format(errorMessage, source.Provider.GetType()));
      }

      var expression = Expression.Call(LockTraits<TSource>.Method, source.Expression, Expression.Constant(lockMode), Expression.Constant(lockBehavior));
      return source.Provider.CreateQuery<TSource>(expression);
    }

    /// <summary>
    /// Checks if <paramref name="source"/> value is contained in the specified list of values.
    /// </summary>
    /// <typeparam name="T">Type of value to check.</typeparam>
    /// <param name="source">Source value.</param>
    /// <param name="values">List of values to check.</param>
    /// <returns><see langword="True"/> if <paramref name="source"/> contains in the list of values, otherwise returns <see langword="false"/>.</returns>
    /// <remarks>LINQ translator detects this method and converts it to appropriate <see langword="Contains"/> method.</remarks>
    public static bool In<T>(this T source, params T[] values) =>
      In(source, (IEnumerable<T>) values);

    /// <summary>
    /// Checks if <paramref name="source"/> value is contained in the specified list of values.
    /// </summary>
    /// <typeparam name="T">Type of value to check.</typeparam>
    /// <param name="source">Source value.</param>
    /// <param name="values">List of values to check.</param>
    /// <returns><see langword="True"/> if <paramref name="source"/> contains in the list of values, otherwise returns <see langword="false"/>.</returns>
    /// <remarks>LINQ translator detects this method and converts it to appropriate <see langword="Contains"/> method.</remarks>
    public static bool In<T>(this T source, IEnumerable<T> values) =>
      values == null ? false : values.Contains(source);

    /// <summary>
    /// Checks if <paramref name="source"/> value is contained in the specified list of values.
    /// </summary>
    /// <typeparam name="T">Type of value to check.</typeparam>
    /// <param name="source">Source value.</param>
    /// <param name="algorithm">Translation algorithm.</param>
    /// <param name="values">List of values to check.</param>
    /// <returns><see langword="True"/> if <paramref name="source"/> contains in the list of values, otherwise returns <see langword="false"/>.</returns>
    /// <remarks>LINQ translator detects this method and converts it to appropriate <see langword="Contains"/> method.</remarks>
    public static bool In<T>(this T source, IncludeAlgorithm algorithm, params T[] values) =>
      In(source, algorithm, (IEnumerable<T>) values);

    /// <summary>
    /// Checks if <paramref name="source"/> value is contained in the specified list of values.
    /// </summary>
    /// <typeparam name="T">Type of value to check.</typeparam>
    /// <param name="source">Source value.</param>
    /// <param name="algorithm">Translation algorithm.</param>
    /// <param name="values">List of values to check.</param>
    /// <returns><see langword="True"/> if <paramref name="source"/> contains in the list of values, otherwise returns <see langword="false"/>.</returns>
    /// <remarks>LINQ translator detects this method and converts it to appropriate <see langword="Contains"/> method.</remarks>
#pragma warning disable IDE0060 // Remove unused parameter
    public static bool In<T>(this T source, IncludeAlgorithm algorithm, IEnumerable<T> values) =>
      values == null ? false : values.Contains(source);
#pragma warning restore IDE0060 // Remove unused parameter

#if !NET10_0_OR_GREATER
    /// <summary>
    /// Correlates the elements of two sequences based on matching keys.
    /// </summary>
    /// <typeparam name="TOuter">The type of the elements of the first sequence.</typeparam>
    /// <typeparam name="TInner">The type of the elements of the second sequence.</typeparam>
    /// <typeparam name="TKey">The type of the keys returned by the key selector functions.</typeparam>
    /// <typeparam name="TResult">The type of the result elements.</typeparam>
    /// <param name="outer">The first sequence to join.</param>
    /// <param name="inner">The sequence to join to the first sequence.</param>
    /// <param name="outerKeySelector">A function to extract the join key from each element of the first sequence.</param>
    /// <param name="innerKeySelector">A function to extract the join key from each element of the second sequence.</param>
    /// <param name="resultSelector">A function to create a result element from two matching elements.</param>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException">One of provided arguments is <see langword="null" />.</exception>
    /// <exception cref="NotSupportedException">Queryable is not a <see cref="Xtensive.Orm.Linq"/> query.</exception>
    [Obsolete(".NET 10 has its own LeftJoin method declared, which will conflict with this. Use LeftJoinEx to prepare your code for future .NET change")]
    public static IQueryable<TResult> LeftJoin<TOuter, TInner, TKey, TResult>(this IQueryable<TOuter> outer, IEnumerable<TInner> inner, Expression<Func<TOuter, TKey>> outerKeySelector, Expression<Func<TInner, TKey>> innerKeySelector, Expression<Func<TOuter, TInner, TResult>> resultSelector)
    {
      ArgumentNullException.ThrowIfNull(outer);
      ArgumentNullException.ThrowIfNull(inner);
      ArgumentNullException.ThrowIfNull(outerKeySelector);
      ArgumentNullException.ThrowIfNull(innerKeySelector);
      ArgumentNullException.ThrowIfNull(resultSelector);

      var outerProviderType = outer.Provider.GetType();
      if (outerProviderType != WellKnownOrmTypes.QueryProvider) {
        var errorMessage = Strings.ExLeftJoinDoesNotSupportQueryProviderOfTypeX;
        throw new NotSupportedException(string.Format(errorMessage, outer.Provider.GetType()));
      }

      var genericMethod = WellKnownMembers.Queryable.ExtensionLeftJoin.MakeGenericMethod(new[] { typeof(TOuter), typeof(TInner), typeof(TKey), typeof(TResult) });
      var expression = Expression.Call(null, genericMethod, new[] { outer.Expression, GetSourceExpression(inner), outerKeySelector, innerKeySelector, resultSelector });
      return outer.Provider.CreateQuery<TResult>(expression);
    }
#endif


    public static IQueryable<TResult> LeftOuterJoin<TOuter, TInner, TKey, TResult>(this IQueryable<TOuter> outer, IEnumerable<TInner> inner, Expression<Func<TOuter, TKey>> outerKeySelector, Expression<Func<TInner, TKey>> innerKeySelector, Expression<Func<TOuter, TInner, TResult>> resultSelector) =>
        LeftJoinEx(outer, inner, outerKeySelector, innerKeySelector, resultSelector);

    /// <summary>
    /// Correlates the elements of two sequences based on matching keys.
    /// </summary>
    /// <typeparam name="TOuter">The type of the elements of the first sequence.</typeparam>
    /// <typeparam name="TInner">The type of the elements of the second sequence.</typeparam>
    /// <typeparam name="TKey">The type of the keys returned by the key selector functions.</typeparam>
    /// <typeparam name="TResult">The type of the result elements.</typeparam>
    /// <param name="outer">The first sequence to join.</param>
    /// <param name="inner">The sequence to join to the first sequence.</param>
    /// <param name="outerKeySelector">A function to extract the join key from each element of the first sequence.</param>
    /// <param name="innerKeySelector">A function to extract the join key from each element of the second sequence.</param>
    /// <param name="resultSelector">A function to create a result element from two matching elements.</param>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException">One of provided arguments is <see langword="null" />.</exception>
    /// <exception cref="NotSupportedException">Queryable is not a <see cref="Xtensive.Orm.Linq"/> query.</exception>
    public static IQueryable<TResult> LeftJoinEx<TOuter, TInner, TKey, TResult>(this IQueryable<TOuter> outer, IEnumerable<TInner> inner, Expression<Func<TOuter, TKey>> outerKeySelector, Expression<Func<TInner, TKey>> innerKeySelector, Expression<Func<TOuter, TInner, TResult>> resultSelector)
    {
      ArgumentNullException.ThrowIfNull(outer);
      ArgumentNullException.ThrowIfNull(inner);
      ArgumentNullException.ThrowIfNull(outerKeySelector);
      ArgumentNullException.ThrowIfNull(innerKeySelector);
      ArgumentNullException.ThrowIfNull(resultSelector);

      // the check is faster, like 100x faster than cached type, the less overhead - the better
      if (outer.Provider.GetType() != typeof(Orm.Linq.QueryProvider)) {
        var errorMessage = Strings.ExLeftJoinDoesNotSupportQueryProviderOfTypeX;
        throw new NotSupportedException(string.Format(errorMessage, outer.Provider.GetType()));
      }

      var genericMethod = WellKnownMembers.Queryable.ExtensionLeftJoinEx.MakeGenericMethod(new[] { typeof(TOuter), typeof(TInner), typeof(TKey), typeof(TResult) });
      var expression = Expression.Call(genericMethod, outer.Expression, GetSourceExpression(inner), outerKeySelector, innerKeySelector, resultSelector);
      return outer.Provider.CreateQuery<TResult>(expression);
    }

    /// <summary>
    /// Runs query to database asynchronously and returns completed task for other <see cref="IQueryable{T}"/>.
    /// </summary>
    /// <remarks>Multiple active operations in the same session instance are not supported. Use
    /// <see langword="await"/> to ensure that all asynchronous operations have completed before calling
    /// another method in this session.</remarks>
    /// <typeparam name="T">Type of elements in sequence.</typeparam>
    /// <param name="source">Query to run asynchronous.</param>
    /// <returns>A task which runs query.</returns>
    public static Task<QueryResult<T>> ExecuteAsync<T>(this IQueryable<T> source) =>
      ExecuteAsync(source, CancellationToken.None);

    /// <summary>
    /// Runs query to database asynchronously  and returns completed task for other <see cref="IQueryable{T}"/>.
    /// </summary>
    /// <remarks>Multiple active operations in the same session instance are not supported. Use
    /// <see langword="await"/> to ensure that all asynchronous operations have completed before calling
    /// another method in this session.</remarks>
    /// <typeparam name="T">Type of elements in sequence.</typeparam>
    /// <param name="source">Query to run asynchronous.</param>
    /// <param name="cancellationToken">Token to cancel operation.</param>
    /// <returns>A task which runs query.</returns>
    public static async Task<QueryResult<T>> ExecuteAsync<T>(this IQueryable<T> source, CancellationToken cancellationToken)
    {
      return source.Provider is QueryProvider queryProvider
        ? await queryProvider.ExecuteSequenceAsync<T>(source.Expression, cancellationToken).ConfigureAwaitFalse()
        : new QueryResult<T>(source.AsEnumerable());
    }

    #region Private / internal members

    private static Expression GetSourceExpression<TSource>(IEnumerable<TSource> source)
    {
      var queryable = source as IQueryable<TSource>;
      if (queryable!=null)
        return queryable.Expression;
      return Expression.Constant(source, typeof (IEnumerable<TSource>));
    }

    #endregion
  }
}
