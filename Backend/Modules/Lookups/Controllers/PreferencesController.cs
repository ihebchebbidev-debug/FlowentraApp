using MyApi.Modules.Lookups.DTOs;
using MyApi.Modules.Lookups.Services;
using MyApi.Modules.Shared.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace MyApi.Modules.Lookups.Controllers
{
    [ApiController]
    // NOTE: routed under api/lookups/preferences (not api/[controller]) so it does not
    // collide with MyApi.Modules.Preferences.Controllers.PreferencesController, which also
    // resolves to api/Preferences. Two controllers on the same template throw
    // AmbiguousMatchException whenever api/Preferences/{userId} is hit.
    [Route("api/lookups/preferences")]
    [Authorize]
    public class PreferencesController : ControllerBase
    {
        private readonly IPreferencesService _preferencesService;
        private readonly ILogger<PreferencesController> _logger;

        public PreferencesController(IPreferencesService preferencesService, ILogger<PreferencesController> logger)
        {
            _preferencesService = preferencesService;
            _logger = logger;
        }

        // A user may only read/write their own preferences; main admins may act on anyone's.
        private bool IsMainAdmin()
            => User.FindFirst("login_type")?.Value == "admin"
               || User.FindFirst("UserType")?.Value == "MainAdminUser";

        private bool IsSelfOrAdmin(string userId)
        {
            if (IsMainAdmin()) return true;
            var claim = User.FindFirst("UserId") ?? User.FindFirst(ClaimTypes.NameIdentifier);
            return claim != null && claim.Value == userId;
        }

        [HttpGet("{userId}")]
        public async Task<IActionResult> GetUserPreferences(string userId)
        {
            try
            {
                if (string.IsNullOrEmpty(userId))
                {
                    return BadRequest("User ID is required");
                }

                if (!IsSelfOrAdmin(userId))
                {
                    return Forbid();
                }

                var preferences = await _preferencesService.GetUserPreferencesAsync(userId);
                
                if (preferences == null)
                {
                    return NotFound("User preferences not found");
                }

                return Ok(new ApiResponse<PreferencesResponse>
                {
                    Success = true,
                    Message = "User preferences retrieved successfully",
                    Data = preferences
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting user preferences");
                return StatusCode(500, new ApiResponse<object>
                {
                    Success = false,
                    Message = "Internal server error"
                });
            }
        }

        [HttpPost("{userId}")]
        public async Task<IActionResult> CreateUserPreferences(string userId, [FromBody] CreatePreferencesRequest request)
        {
            try
            {
                if (string.IsNullOrEmpty(userId))
                {
                    return BadRequest("User ID is required");
                }

                if (!IsSelfOrAdmin(userId))
                {
                    return Forbid();
                }

                var preferences = await _preferencesService.CreateUserPreferencesAsync(userId, request);

                return Ok(new ApiResponse<PreferencesResponse>
                {
                    Success = true,
                    Message = "User preferences created successfully",
                    Data = preferences
                });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new ApiResponse<object>
                {
                    Success = false,
                    Message = ex.Message
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error creating user preferences");
                return StatusCode(500, new ApiResponse<object>
                {
                    Success = false,
                    Message = "Internal server error"
                });
            }
        }

        [HttpPut("{userId}")]
        public async Task<IActionResult> UpdateUserPreferences(string userId, [FromBody] UpdatePreferencesRequest request)
        {
            try
            {
                if (string.IsNullOrEmpty(userId))
                {
                    return BadRequest("User ID is required");
                }

                if (!IsSelfOrAdmin(userId))
                {
                    return Forbid();
                }

                var preferences = await _preferencesService.UpdateUserPreferencesAsync(userId, request);
                
                if (preferences == null)
                {
                    return NotFound("User preferences not found");
                }

                return Ok(new ApiResponse<PreferencesResponse>
                {
                    Success = true,
                    Message = "User preferences updated successfully",
                    Data = preferences
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error updating user preferences");
                return StatusCode(500, new ApiResponse<object>
                {
                    Success = false,
                    Message = "Internal server error"
                });
            }
        }

        [HttpDelete("{userId}")]
        public async Task<IActionResult> DeleteUserPreferences(string userId)
        {
            try
            {
                if (string.IsNullOrEmpty(userId))
                {
                    return BadRequest("User ID is required");
                }

                if (!IsSelfOrAdmin(userId))
                {
                    return Forbid();
                }

                var success = await _preferencesService.DeleteUserPreferencesAsync(userId);
                
                if (!success)
                {
                    return NotFound("User preferences not found");
                }

                return Ok(new ApiResponse<object>
                {
                    Success = true,
                    Message = "User preferences deleted successfully"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error deleting user preferences");
                return StatusCode(500, new ApiResponse<object>
                {
                    Success = false,
                    Message = "Internal server error"
                });
            }
        }
    }
}
