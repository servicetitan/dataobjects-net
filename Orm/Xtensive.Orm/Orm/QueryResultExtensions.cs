// Copyright (C) 2020 Xtensive LLC.
// This code is distributed under MIT license terms.
// See the License.txt file in the project root for more information.

using Xtensive.Core;
using Xtensive.Orm.Linq.Expressions;

namespace Xtensive.Orm;

internal static class QueryResultExtensions
{
  public static TResult ToScalar<TResult>(this in QueryResult<TResult> sequence, ResultAccessMethod resultAccessMethod) =>
    resultAccessMethod switch {
      ResultAccessMethod.First => sequence.First(),
      ResultAccessMethod.FirstOrDefault => sequence.FirstOrDefault(),
      ResultAccessMethod.Single => sequence.Single(),
      ResultAccessMethod.SingleOrDefault => sequence.SingleOrDefault(),
      _ => throw new InvalidOperationException("Query is not scalar.")
    };

  public static async ValueTask<TResult> ToScalarAsync<TResult>(this QueryResult<TResult> sequence, ResultAccessMethod resultAccessMethod)
  {
    if (resultAccessMethod is not (ResultAccessMethod.First or ResultAccessMethod.FirstOrDefault
        or ResultAccessMethod.Single or ResultAccessMethod.SingleOrDefault)) {
      throw new InvalidOperationException("Query is not scalar.");
    }

    await using var enumerator = sequence.GetAsyncEnumerator().ConfigureAwaitFalse();
    if (!await enumerator.MoveNextAsync().ConfigureAwaitFalse()) {
      return resultAccessMethod is ResultAccessMethod.First or ResultAccessMethod.Single
        ? throw new InvalidOperationException(Strings.ExSequenceContainsNoElements)
        : default;
    }
    var result = enumerator.Current;
    if (resultAccessMethod is ResultAccessMethod.Single or ResultAccessMethod.SingleOrDefault
        && await enumerator.MoveNextAsync().ConfigureAwaitFalse()) {
      throw new InvalidOperationException(Strings.ExSequenceContainsMoreThanOneElement);
    }
    return result;
  }
}
