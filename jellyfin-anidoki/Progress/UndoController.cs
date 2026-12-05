using System;
using jellyfin_anidoki.Common;
using jellyfin_anidoki.Matching;
using jellyfin_anidoki.Operations;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace jellyfin_anidoki.Progress;

/// <summary>
/// Phase 7 D8: Undo on a playback toast or manual card. Always the signed-in user's own operation. Unlike the popup's
/// routes it answers while the admin has the user pages off, because it only reverses a write AniDōki made for the viewer.
/// </summary>
[ApiController]
[Route("AniDoki/user/progress/undo")]
[Authorize]
[MatchErrors]
public sealed class UndoController(ProgressUndo undo, EntryEditor editor, OperationRunner runner, OperationStore store, IUserManager users) : ControllerBase {
    /// <summary>Starts one Edit operation that restores each entry, unless it changed on the tracker since.</summary>
    [HttpPost]
    public ActionResult<UndoStarted> Undo([FromBody] UndoRequest request) {
        if (Me() is not { } user)
            return Unauthorized();
        switch (undo.Check(user, request)) {
            case UndoCheck.NotFound:
                return NotFound();
            case UndoCheck.Forbidden:
                return Forbid();
            case UndoCheck.Invalid invalid:
                return UnprocessableEntity(invalid.Message);
            case UndoCheck.Refused refused:
                return Conflict(new UndoRefused(refused.Reason));
            case UndoCheck.Ready ready:
                OperationRunner.Handle? handle = runner.Enqueue(user, OperationKind.Edit, ready.Source, operation => editor.Run(ready.Edits, operation));
                return handle == null
                    ? StatusCode(StatusCodes.Status503ServiceUnavailable, "Nothing was undone.")
                    : Accepted(new UndoStarted(handle.OperationId, ready.Restored));
            default:
                return NotFound();
        }
    }

    /// <summary>The undo's results, one per entry, read the same way as a popup edit's.</summary>
    [HttpGet("{operationId:guid}")]
    public ActionResult<EditOutcomeContract> Read(Guid operationId) {
        if (Me() is not { } user)
            return Unauthorized();
        if (store.Read(operationId) is not { Kind: OperationKind.Edit } view)
            return NotFound();
        return view.UserId != user ? Forbid() : Ok(EntryEditor.Results(view, store.ReadActions(operationId)));
    }

    private Guid? Me() => users.GetUser(User, null)?.Id;
}
