namespace MuseSpace.Contracts.Chapters;
public sealed record RoleNextPlacementRequest(Guid ExpectedTaskId,uint ExpectedChapterVersion,string ExpectedDraftHash,
    Guid ExpectedSelectionId,string Title,string Goal,string Summary);
