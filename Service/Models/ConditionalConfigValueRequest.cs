namespace Service.Models;

public sealed record ConditionalConfigValueRequest(string Expected, string Value);

public sealed record RevisionConfigValueRequest(Guid ExpectedRevision, string Value);

public sealed record ConfigValueRevisionResponse(Guid Revision);
