using System.Text.Json.Serialization;
using Atlas.Shared.Result;

namespace Atlas.App.Models;

/// <summary>
/// Contexte de sérialisation System.Text.Json *source-generated* pour les DTOs client. Indispensable
/// sur la tête WebAssembly (trimming AOT) : évite la sérialisation par réflexion (warning IL2026) qui
/// casserait au runtime une fois l'app trimmée.
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LoginRequest))]
[JsonSerializable(typeof(RegisterRequest))]
[JsonSerializable(typeof(ResendVerificationRequest))]
[JsonSerializable(typeof(ForgotPasswordRequest))]
[JsonSerializable(typeof(ResetPasswordRequest))]
[JsonSerializable(typeof(AccessTokenResponse))]
[JsonSerializable(typeof(VerifyTwoFactorRequest))]
[JsonSerializable(typeof(CompanySummaryResponse))]
[JsonSerializable(typeof(PagedResult<CompanySummaryResponse>))]
[JsonSerializable(typeof(CompanyResponse))]
[JsonSerializable(typeof(DiffusionResponse))]
[JsonSerializable(typeof(CompanyFavoriteResponse))]
[JsonSerializable(typeof(System.Collections.Generic.IReadOnlyList<CompanyFavoriteResponse>))]
[JsonSerializable(typeof(AddCompanyFavoriteRequest))]
[JsonSerializable(typeof(ConnectInpiRequest))]
[JsonSerializable(typeof(InpiConnectionStatusResponse))]
[JsonSerializable(typeof(TimelineItemResponse))]
[JsonSerializable(typeof(CursorPage<TimelineItemResponse>))]
[JsonSerializable(typeof(SetFeedItemStateRequest))]
[JsonSerializable(typeof(FavoriteMentionResponse))]
internal sealed partial class AtlasJsonContext : JsonSerializerContext;
