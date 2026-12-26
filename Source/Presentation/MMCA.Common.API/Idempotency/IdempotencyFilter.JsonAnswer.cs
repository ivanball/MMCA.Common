using System.Net.Mime;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace MMCA.Common.API.Idempotency;

/// <content>The format of an answer that can be replayed.</content>
public sealed partial class IdempotencyFilter
{
    /// <summary>
    /// Holds the first answer to JSON, the only shape a replay can have (the record is JSON), so a caller
    /// that prefers XML gets one format for the same key and not two. An error answer keeps its own type:
    /// it is never stored.
    /// </summary>
    private static ActionExecutedContext AnswerInJson(ActionExecutedContext executed)
    {
        if (executed.Result is ObjectResult { Value: not null } objectResult
            && IsSuccess(objectResult.StatusCode ?? StatusCodes.Status200OK))
        {
            objectResult.ContentTypes = [MediaTypeNames.Application.Json];
        }

        return executed;
    }
}
