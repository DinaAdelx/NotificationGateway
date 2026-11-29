using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using NotificationGateway.API.Authentication;
using NotificationGateway.Application.Users.LoginUser;
using NotificationGateway.Application.Users.RegisterUser;

namespace NotificationGateway.API.Controllers;

[ApiController]
[Route("api/v1/auth")]
public class AuthController(
    IMediator mediator,
    NotificationContext context) : ControllerBase
{
    /// <summary>Public self-registration always assigns the Customer role (no caller-supplied privilege escalation).</summary>
    public record RegisterRequest(
        string Email,
        string Password,
        string FullName);

    public record AdminProvisionRequest(
        string Email,
        string Password,
        string FullName,
        string Role = "Admin");

    public record LoginRequest(
        string Email,
        string Password);

    [HttpPost("register")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> Register([FromBody] RegisterRequest request, CancellationToken ct)
    {
        if (context.TenantId == Guid.Empty || context.ApplicationId == Guid.Empty)
            return Unauthorized(new { message = "Valid tenant and application context are required (via X-Tenant-Id / X-Application-Id headers or claims)." });

        try
        {
            var cmd = new RegisterUserCommand(
                context.TenantId,
                context.ApplicationId,
                request.Email,
                request.Password,
                request.FullName,
                "Customer");

            var result = await mediator.Send(cmd, ct);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    /// <summary>Admin-only endpoint to provision Admin or Customer accounts.</summary>
    [HttpPost("admin/provision")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ProvisionUser([FromBody] AdminProvisionRequest request, CancellationToken ct)
    {
        if (context.TenantId == Guid.Empty || context.ApplicationId == Guid.Empty)
            return Unauthorized(new { message = "Valid tenant and application context are required." });

        try
        {
            var cmd = new RegisterUserCommand(
                context.TenantId,
                context.ApplicationId,
                request.Email,
                request.Password,
                request.FullName,
                request.Role);

            var result = await mediator.Send(cmd, ct);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    [HttpPost("login")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken ct)
    {
        if (context.TenantId == Guid.Empty || context.ApplicationId == Guid.Empty)
            return Unauthorized(new { message = "Valid tenant and application context are required (via X-Tenant-Id / X-Application-Id headers or claims)." });

        try
        {
            var cmd = new LoginUserCommand(
                context.TenantId,
                context.ApplicationId,
                request.Email,
                request.Password);

            var result = await mediator.Send(cmd, ct);
            return Ok(result);
        }
        catch (UnauthorizedAccessException ex)
        {
            return Unauthorized(new { message = ex.Message });
        }
    }
}
