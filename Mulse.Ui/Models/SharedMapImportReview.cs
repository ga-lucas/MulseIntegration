namespace Mulse.Ui.Models;

public sealed record SharedMapImportReview(
    BizTalkSharedMapConversionViewModel Proposal,
    Dictionary<string, string> Owner,
    MappingWorkspaceSession Workspace,
    MappingOperationTicket Ticket,
    PendingMappingInputs Inputs,
    long InputRevision,
    Func<bool> IsProposalCurrent);
