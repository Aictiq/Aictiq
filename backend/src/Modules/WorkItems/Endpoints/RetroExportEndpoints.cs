using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Aictiq.Modules.Tenancy;
using Aictiq.Modules.WorkItems.Retros;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;

namespace Aictiq.Modules.WorkItems.Endpoints;

/// <summary>
/// A retro as a file to download, Markdown or CSV. The file is rendered from the caller's own
/// board (<see cref="RetroReadModel.BuildAsync"/>) and the retro's actions, and from nothing
/// else, so it never holds more than the caller's screen: no hidden card, no author in an
/// anonymous retro, no totals before Discuss.
/// </summary>
public static class RetroExportEndpoints
{
    public static IEndpointRouteBuilder MapRetroExportEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGroup("/orgs/{orgSlug}/retros").WithTags("Retrospectives").RequireAuthorization()
            .MapGet("/{retroId:guid}/export", Export).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        return api;
    }

    /// <summary>
    /// <c>format=md</c> (the default) or <c>csv</c>; anything else is a 422. Downloaded as an
    /// attachment; like every API response it is <c>no-store</c>.
    /// </summary>
    private static async Task<IResult> Export(Guid retroId, string? format, RetroAccess access, RetroReadModel board, TenancyDbContext tenancy,
        ICurrentUser user, CancellationToken ct)
    {
        if (await access.FindAsync(retroId, track: false, ct) is not { } visible) return Results.NotFound();
        var kind = string.IsNullOrWhiteSpace(format) ? "md" : format.Trim().ToLowerInvariant();
        if (kind is not ("md" or "csv"))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["format"] = ["Choose md or csv."] },
                statusCode: StatusCodes.Status422UnprocessableEntity, type: ProblemTypes.Validation);

        var retro = visible.Retro;
        var view = await board.BuildAsync(retro, user.UserId, ct);
        var actions = await board.ActionListAsync(retro, ct);
        var name = $"retro-{view.ProjectKey}-{FileNamePart(view.SprintName)}.{kind}";
        if (kind == "csv")
            // With a byte order mark, so a spreadsheet opens it as UTF-8 rather than guessing.
            return Results.File([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(RetroCsv.Board(view, actions))], "text/csv; charset=utf-8", name);
        var team = await tenancy.Teams.AsNoTracking().Where(x => x.Id == retro.TeamId).Select(x => x.Name).FirstOrDefaultAsync(ct);
        return Results.File(Encoding.UTF8.GetBytes(RetroMarkdown.Board(view, actions, team)), "text/markdown; charset=utf-8", name);
    }

    /// <summary>
    /// The sprint's name for a file name: letters (any script; the header's <c>filename*</c>
    /// carries them as UTF-8) and digits, every other run of characters one hyphen, at most 60
    /// characters. No quote, separator or line break survives; a name with no letter or digit is "sprint".
    /// </summary>
    private static string FileNamePart(string sprintName)
    {
        var text = new StringBuilder();
        // Composed first, so an accent typed as a separate mark stays on its letter.
        foreach (var c in sprintName.Trim().Normalize(NormalizationForm.FormC))
            if (char.IsLetterOrDigit(c)) text.Append(char.ToLowerInvariant(c));
            else if (text.Length > 0 && text[^1] != '-') text.Append('-');
        var part = text.ToString().Trim('-');
        return part.Length == 0 ? "sprint" : part[..Math.Min(part.Length, 60)].TrimEnd('-');
    }
}
