using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Application;

public sealed record Investigation(string Area,string Approach,string Status,string Notes,
    IReadOnlyList<string> EvidenceIds,string? PullRequestUrl,IReadOnlyList<string>? TargetKeys=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? Repository=null);

public sealed record CompactInvestigationRow(
    string Id,
    long Revision,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? Repository,
    string Area,
    string Approach,
    string Status,
    string NotesPreview,
    int EvidenceCount,
    int TargetKeysCount,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? PullRequestUrl,
    DateTimeOffset UpdatedAt);

public sealed partial class LabService
{
    private const string InvestigationKind="investigation";
    private static readonly string[] ValidInvestigationStatuses =
        ["in_progress", "dead_end", "inconclusive", "supported", "abandoned", "pr_open", "pr_merged", "pr_closed"];

    public NotebookRecord RecordInvestigation(Investigation investigation,long? expectedRevision=null)
    {
        string id=InvestigationPrefix(investigation.Area)+InvestigationKey(investigation.Approach);
        bool pullRequestStatus=investigation.Status is "pr_open" or "pr_merged" or "pr_closed";
        if (!ValidInvestigationStatuses.Contains(investigation.Status, StringComparer.Ordinal))
            throw new LabException("invalid_request", $"Invalid investigation status '{investigation.Status}'. Allowed values: {string.Join(", ", ValidInvestigationStatuses)}.");
        if (string.IsNullOrWhiteSpace(investigation.Notes) || investigation.Notes.Length > 8192)
            throw new LabException("invalid_request", "Investigation 'notes' must be a non-empty string of at most 8192 characters.");
        if (investigation.EvidenceIds is null || investigation.EvidenceIds.Count > 32 ||
            investigation.EvidenceIds.Any(eid => string.IsNullOrWhiteSpace(eid) || eid.Length > 256) ||
            investigation.EvidenceIds.Distinct(StringComparer.Ordinal).Count() != investigation.EvidenceIds.Count)
            throw new LabException("invalid_request", "Investigation 'evidence_ids' must contain at most 32 distinct non-empty record IDs (max 256 chars each).");
        if (expectedRevision is <= 0)
            throw new LabException("invalid_request", "Field 'expected_revision' must be a positive integer.");

        string? url=investigation.PullRequestUrl;
        if (pullRequestStatus && url is null || url is not null &&
            (url.Length>2048 || !Uri.TryCreate(url,UriKind.Absolute,out var uri) ||
             uri.Scheme!=Uri.UriSchemeHttps || uri.Host.Length==0 || uri.UserInfo.Length!=0 ||
             url.Any(char.IsWhiteSpace)))
            throw new LabException("invalid_request","Pull request statuses (pr_open, pr_merged, pr_closed) require an absolute HTTPS 'pull_request_url' without credentials or whitespace.");

        string? normalizedRepo = NormalizeRepository(investigation.Repository);
        if (investigation.TargetKeys is not null || expectedRevision is not null || normalizedRepo is null)
        {
            IReadOnlyList<string> previousKeys=[];
            string? previousRepo = null;
            if (expectedRevision is not null)
            {
                var previous=Catalog.Get(id);
                if (previous.Revision!=expectedRevision)
                    throw new LabException("revision_conflict","Expected investigation revision is stale.");
                var prevObj=Wire.Deserialize<Investigation>(previous.Json);
                previousKeys=prevObj.TargetKeys??[];
                previousRepo=prevObj.Repository;
            }
            string? effectiveRepo = normalizedRepo ?? previousRepo ?? DefaultRepository;
            if (investigation.TargetKeys is not null || expectedRevision is not null)
            {
                var supplied=investigation.TargetKeys is null?[]:NormalizeTargetKeys(investigation.TargetKeys);
                var merged=NormalizeTargetKeys(previousKeys.Concat(supplied)
                    .Distinct(StringComparer.Ordinal).ToArray(),allowEmpty:true);
                investigation=investigation with { TargetKeys=merged.Length==0?null:merged, Repository=effectiveRepo };
            }
            else
            {
                investigation=investigation with { Repository=effectiveRepo };
            }
        }
        else
        {
            investigation=investigation with { Repository=normalizedRepo };
        }
        foreach (string evidenceId in investigation.EvidenceIds) Catalog.Get(evidenceId);
        return Catalog.Put(id,InvestigationKind,investigation,expectedRevision);
    }

    public Page<NotebookRecord> Investigations(string? area,int limit,string? cursor,IReadOnlyList<string>? targetKeys=null,
        string? repository=null,bool allRepositories=false,string? status=null,string? prefix=null,string sort="id",bool compact=false)
    {
        if (area is not null && targetKeys is not null)
            throw new LabException("invalid_request","Choose either an 'area' or a set of exact 'target_keys'.");
        if (area is not null && prefix is not null)
            throw new LabException("invalid_request","Choose either exact 'area' or area 'prefix', not both.");
        if (prefix is not null && targetKeys is not null)
            throw new LabException("invalid_request","Choose either area 'prefix' or exact 'target_keys', not both.");
        if (sort is not ("id" or "recent"))
            throw new LabException("invalid_request","Investigations 'sort' must be 'id' or 'recent'.");

        string[]? keys=targetKeys is null?null:NormalizeTargetKeys(targetKeys);
        string? effectiveRepo=ResolveRepositoryScope(repository,allRepositories);
        string[]? statuses=ParseStatusFilter(status,ValidInvestigationStatuses);
        string? idPrefix=area is not null
            ? InvestigationPrefix(area)
            : prefix is not null
                ? "investigation:" + NormalizeAreaPrefix(prefix)
                : null;

        bool hasExtraFilters=effectiveRepo is not null || statuses is not null || prefix is not null || sort!="id" || compact;
        string cursorScope=hasExtraFilters
            ? "f:" + Wire.Hash(new { area, prefix, keys, effectiveRepo, statuses, sort, compact })[..16] + "/"
            : (keys is null ? area ?? "*" : "keys:" + Wire.Hash(keys)) + "/";
        if (cursor is not null && !cursor.StartsWith(cursorScope,StringComparison.Ordinal))
            throw new LabException("invalid_cursor","Cursor belongs to different investigation filters.");
        var page=Catalog.List(InvestigationKind,limit,cursor?[cursorScope.Length..],includeOversizedFirst:true,
            prefix:idPrefix,investigationTargetKeys:keys,repository:effectiveRepo,statuses:statuses,sort:sort,
            maxPageBytes:compact?0:60000);
        return page.NextCursor is null?page:page with { NextCursor=cursorScope+page.NextCursor };
    }

    public Page<CompactInvestigationRow> CompactInvestigations(string? area,int limit,string? cursor,IReadOnlyList<string>? targetKeys=null,
        string? repository=null,bool allRepositories=false,string? status=null,string? prefix=null,string sort="id")
    {
        var page=Investigations(area,limit,cursor,targetKeys,repository,allRepositories,status,prefix,sort,compact:true);
        var rows=new List<CompactInvestigationRow>(page.Rows.Count);
        int bytes=0;
        bool truncated=page.Truncated;
        string? nextCursor=page.NextCursor;
        foreach (var rec in page.Rows)
        {
            var inv=Wire.Deserialize<Investigation>(rec.Json);
            string preview=inv.Notes.Replace('\r',' ').Replace('\n',' ').Trim();
            if (preview.Length>160) preview=preview[..157]+"...";
            var compactRow=new CompactInvestigationRow(rec.Id,rec.Revision,inv.Repository,inv.Area,inv.Approach,inv.Status,
                preview,inv.EvidenceIds.Count,inv.TargetKeys?.Count??0,inv.PullRequestUrl,rec.CreatedAt);
            int size=System.Text.Encoding.UTF8.GetByteCount(Wire.Serialize(compactRow));
            if (rows.Count>0 && bytes+size>56000)
            {
                truncated=true;
                string scope=page.NextCursor is not null
                    ? page.NextCursor[..(page.NextCursor.IndexOf('/')+1)]
                    : "f:" + Wire.Hash(new { area, prefix, keys=targetKeys is null?null:NormalizeTargetKeys(targetKeys),
                        effectiveRepo=ResolveRepositoryScope(repository,allRepositories),
                        statuses=ParseStatusFilter(status,ValidInvestigationStatuses), sort, compact=true })[..16] + "/";
                nextCursor=scope+rows[^1].Id;
                break;
            }
            rows.Add(compactRow);
            bytes+=size;
        }
        return new(rows,truncated,nextCursor);
    }

    public NotebookRecord GetInvestigation(string area,string approach) =>
        Catalog.Get(InvestigationPrefix(area)+InvestigationKey(approach));

    private static string InvestigationPrefix(string area) => $"investigation:{InvestigationKey(area)}:";

    private static string[] NormalizeTargetKeys(IReadOnlyList<string> keys,bool allowEmpty=false)
    {
        if (keys.Count>32 || !allowEmpty && keys.Count==0 || keys.Any(key=>
            string.IsNullOrWhiteSpace(key) || key.Length>512 || key.Any(char.IsControl)))
            throw new LabException("invalid_request","Supply 1–32 'target_keys' of up to 512 characters each.");
        return keys.Select(key=>key.Trim().Replace('\\','/'))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private static string InvestigationKey(string value)
    {
        if (value is null || value.Length is <1 or >160 || !InvestigationKeyPattern().IsMatch(value))
            throw new LabException("invalid_request","Fields 'area' and 'approach' must contain 1–160 lowercase ASCII letters, digits, or hyphens, with no leading or trailing hyphen.");
        return value;
    }

    private static string NormalizeAreaPrefix(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 160 || value.Any(c => !((c is >= 'a' and <= 'z') || (c is >= '0' and <= '9') || c == '-')))
            throw new LabException("invalid_request","Field 'prefix' must contain 1–160 lowercase ASCII letters, digits, or hyphens.");
        return value;
    }

    [GeneratedRegex(@"\A[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\z",RegexOptions.CultureInvariant)]
    private static partial Regex InvestigationKeyPattern();
}
