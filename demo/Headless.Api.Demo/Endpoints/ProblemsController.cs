using FluentValidation;
using Headless;
using Headless.Api;
using Headless.Primitives;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Demo.Endpoints;

[ApiController]
[Route("/mvc")]
#pragma warning disable CA1024 // Use properties where appropriate
public sealed class ProblemsController : ApiControllerBase
{
    [Authorize(Policy = "NamePolicy")]
    [HttpGet("policy-authorized")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetPolicyAuthorized()
    {
        return Ok();
    }

    [Authorize]
    [HttpGet("authorized")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetAuthorized()
    {
        return Ok();
    }

    [HttpGet("malformed-syntax")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetMalformedSyntax()
    {
        return MalformedSyntax();
    }

    [HttpPost("entity-not-found")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesErrorCode(StatusCodes.Status404NotFound, DemoErrorCodes.EntityNotFound)]
    public ActionResult GetEntityNotFound()
    {
        throw Error.NotFound(DemoErrorCodes.EntityNotFound, "The entity does not exist.");
    }

    [HttpPost("internal-error")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetInternalError()
    {
        throw new InvalidOperationException("This is a test exception.");
    }

    [HttpPost("conflict")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesErrorCode(StatusCodes.Status409Conflict, DemoErrorCodes.Conflict)]
    public ActionResult GetConflict()
    {
        throw Error.Conflict(DemoErrorCodes.Conflict, "Error message");
    }

    [HttpPost("unprocessable-entity")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetUnprocessableEntity()
    {
        throw new ValidationException([new("Property", "Error message") { ErrorCode = "error-code" }]);
    }
}
