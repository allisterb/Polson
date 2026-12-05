"""The agent's question to the director, and the wait for an answer.

**The other half of `interject`.** That one carries words the director volunteered; this carries a
question the agent stopped to ask. Both cross the same boundary and neither existed on this runtime
until it was built, but they are not symmetrical: an interjection is fire-and-forget, and a question
suspends the work until somebody answers or the wait runs out.

**Why it matters more than it sounds.** A brief is usually a sentence. The two workflows this studio
offers both tell the agent *"Where the brief is silent, decide — and write down that you did"*, and
that instruction was written around a missing capability rather than chosen: on the Antigravity path
the agent asks, the studio renders the options as buttons, and a director settles a direction in one
click without typing a brief at all. Deciding silently is what an agent does when it has nobody to
ask.

**Nothing in the browser had to be built for this.** The studio's run page has rendered question
cards since Milestone 6 — one submit button per option, a free-text box, and a *"Let it decide"*
skip — and it dispatches on a `question.open` event from the record without knowing or caring which
runtime wrote it. `POST /runs/{id}/answer` is likewise already there. So the whole gap was that
nothing on the ADK side ever published the event, and `ObservedRun.answer` returned False.

**Deliberately not `LongRunningFunctionTool`.** ADK ships one, and it is the wrong tool: it ends the
invocation and resumes only when a later message carries a matching `function_call_id`, which needs
a real session store and reopens the resume-and-wall-clock problem that was considered and declined.
A plain tool that awaits a future works instead, for exactly the reason `interject` works — the
studio is mounted on the ADK app, so the page and the agent are in one process and the future is a
local variable rather than a message.

**A question can carry a file** (`attach`): the plan review's `producer_notes.md`, or a render. The page shows it with
the question, a text can be edited in place, and the director's version is written back to the file with the agent
told the diff. The text travels in the record's `question.open` line, so what was reviewed stays on the record.

**The wait is credited back to the deadline.** A director thinking for ninety seconds is not the
agent spending ninety seconds of its allowance, and billing it that way would make asking a question
something an agent should avoid — which is the opposite of the point. See `studio.credit_wait`.
"""

from __future__ import annotations

import asyncio
import difflib
import logging
import os
import threading
from dataclasses import dataclass
from pathlib import Path
from typing import Any

_logger = logging.getLogger("polson.ask")

#: Open questions, per project id, by question id. A dict rather than a deque: unlike interjections
#: these are addressed individually, because the answer names the question it settles.
_pending: dict[str, dict[str, asyncio.Future]] = {}

#: Question ids are per project and monotonic, so `q3` means the same thing to the page, the record
#: and the agent for the life of a run.
_counter: dict[str, int] = {}

_lock = threading.Lock()

#: How long the agent waits. **Far shorter than the Antigravity path's 600s, and deliberately so.**
#: There the director drives the run and a long wait costs nothing; here the wait is credited back to
#: the token deadline but not to the .NET side's `Stage.elapsedMinutes`, and a judge who has opened
#: the page and wandered off should not strand a run for ten minutes. The answer is a button click.
try:
    TIMEOUT = max(15.0, float(os.environ.get("POLSON_ASK_SECONDS", "120")))
except ValueError:
    TIMEOUT = 120.0

#: How long a question with a file attached waits: a plan review (`--review`, `_shared/review.md`). **Longer than
#: `TIMEOUT`, because reading two minutes of producer notes is not a click**, and an edit takes longer still.
#: **Five minutes because that is what `studio.MAX_CREDIT_SECONDS` gives back**: a longer wait nobody answers would be
#: charged to the agent's deadline past the credit, and a review should never cost the work it is reviewing. Raise both
#: together.
try:
    REVIEW_TIMEOUT = max(60.0, float(os.environ.get("POLSON_REVIEW_SECONDS", "300")))
except ValueError:
    REVIEW_TIMEOUT = 300.0

#: What may be attached. Text is shown rendered and can be edited in place; a picture is shown as it is.
TEXT_SUFFIXES = (".md", ".txt")
IMAGE_SUFFIXES = (".png", ".webp", ".jpg", ".jpeg")

#: The largest text that may be put to a director, in characters. The text travels in the record's `question.open`
#: line, so the page and any replay show what was reviewed rather than what the file says later. Notes longer than
#: this are not notes a director will read.
MAX_ATTACHED = 60_000

#: How much of the director's diff goes back to the agent. The file itself holds every edit; this is the summary.
MAX_DIFF = 8_000

#: More than this and it is a form, not a question. The page lays the buttons out in one row.
MAX_OPTIONS = 6

#: A question is a sentence and an option is a phrase. Both reach a browser, and both are clipped
#: rather than refused — a question that arrives truncated is still answerable, and one refused for
#: length costs the agent a turn to discover why.
#:
#: **Clipped at a word, marked with "…", and an option is clipped only on the page.** It used to be
#: cut mid-word and silently, and the cut text was what a click sent back, so the agent's own answer
#: returned to it as "…animate the blackou" (lanternkeeperadk1, 2026-11-14). A click now returns the
#: option as the agent wrote it.
MAX_QUESTION = 500
MAX_OPTION = 120

#: How many questions may be open at once for one project. The agent asks one and waits, so more
#: than one means a second agent in a multi-agent run — or a loop, which this bounds.
MAX_OPEN = 4


# region Public
def pending(project: str) -> list[str]:
    """Ids currently waiting on an answer, oldest first."""
    with _lock:
        return [qid for qid, future in _pending.get(project, {}).items() if not future.done()]


def reply(project: str, question_id: str, *, text: str = "",
          selected: list[str] | None = None, skipped: bool = False, edited: str | None = None) -> bool:
    """Settles an open question. False if there is no such question, or it is already settled.

    `edited` is the attached text as the director left it, when they edited it. The tool, not this, writes it to the
    file, because the tool is bound to the project and knows which file was attached; this only carries it.

    The caller turns that into its own refusal — the studio answers `409` and says the question may
    have timed out or been answered in another window, which this has no vocabulary for.
    """
    with _lock:
        future = _pending.get(project, {}).get(question_id)
        if future is None or future.done():
            return False

        answer = {"text": (text or "").strip(), "selected": list(selected or []),
                  "skipped": bool(skipped), "edited": edited}
        loop = future.get_loop()

    # Set on the future's own loop rather than here. The route runs on the same loop today, so this
    # is the same guard `interject._lock` is: cheap now, and the difference between working and
    # corrupting state the day a route moves to a threadpool.
    loop.call_soon_threadsafe(_settle, future, answer)
    return True


def abandon(project: str) -> int:
    """Skips every open question and returns how many. What a run being torn down does first.

    An agent left awaiting a future nobody will ever resolve does not end, and a run that will not
    end is worse than one that guessed.
    """
    settled = 0
    for question_id in pending(project):
        if reply(project, question_id, skipped=True):
            settled += 1
    return settled


def make_tool(project_dir: str | Path):
    """Builds `ask_director`, bound to one project. None if the record cannot be written.

    Bound rather than parameterised for the reason `_make_peek` is: the project is a property of the
    app, and a project argument the model could set is a way to put a question in front of the wrong
    director.
    """
    try:
        from orchestrator.events import EventLog, timestamp
    except Exception as exc:                                    # pragma: no cover - import guard
        _logger.warning("polson ask: not available (%s)", exc)
        return None

    root = Path(project_dir)
    project = root.name
    log = EventLog(root / "events" / "director.jsonl", "director")

    # A new run owns this project id outright, so nothing from a previous one may still be waiting
    # under it. Normally settles nothing — a run cannot end while an agent is inside a tool call, so
    # the only way to leave one behind is to be killed mid-wait, which is exactly the case Cloud Run
    # supplied twice in one day and the reason `mirror` exists.
    if stale := abandon(project):
        _logger.warning("polson ask: %d stale question(s) dropped for %s", stale, project)

    async def ask_director(question: str, options: list[str], tool_context, attach: str = "") -> dict:
        """Ask the director a question and wait for their answer.

        Use this where the brief is silent on something you cannot settle by drawing — a direction,
        a palette, which of two readings of the subject to take. Offer options wherever you can:
        the director answers by clicking one, so a question with options is settled in a second and
        an open one has to be typed. Put the option you would take first.

        Prefer it to guessing on a decision that is expensive to reverse, and prefer deciding to
        asking on one that is not — a pass is cheap and the record makes it reversible. Do not ask
        permission for each step.

        Args:
            question: What you need to know, in one sentence, in the director's language rather than
                in measurements. They can see the renders and the notes, not your reasoning.
            options: The answers you would accept, best first — for example
                `["Warm and editorial", "Cool and technical"]`. Pass an empty list `[]` for an open
                question. At most 6; longer lists are clipped. Each is a short phrase: the page shows
                120 characters of one and cuts the rest, though a click returns your whole option.
            attach: Optional. A file in the project for them to read with the question, such as
                `producer_notes.md` or the design board's render. A `.md` or `.txt` file can be edited
                in place: their version is written to the file and you get the changes as a diff. A
                question with a file waits longer, because reading takes longer than a click.

        Returns:
            A dict with `answered`, and `answer` carrying what the director said or clicked. When
            `answered` is False, `answer` says why — nobody was there, or they asked you to decide —
            and you should choose, say in a `Stage.note` which you chose and why, and carry on. With a
            file attached, `edited` says whether they changed it and `changes` is the diff.
        """
        asked = _clip((question or "").strip(), MAX_QUESTION)
        if not asked:
            return {"answered": False, "answer": "No question was asked, so nothing was put to the "
                                                 "director. Call this with a question, or decide."}

        # Checked before anything is published, so a file that cannot be shown costs a refusal and not a card.
        attached = _attachment(root, attach) if (attach or "").strip() else None
        if isinstance(attached, str):
            return {"answered": False, "answer": attached + " Nothing was put to the director: fix the file and "
                                                            "ask again, or ask without it."}
        timeout = REVIEW_TIMEOUT if attached else TIMEOUT

        offered = [str(o).strip() for o in (options or []) if str(o).strip()][:MAX_OPTIONS]
        # What the page shows → what the agent wrote, so a click on a clipped option is returned whole.
        meant = {_clip(o, MAX_OPTION): o for o in offered}
        choices = list(meant)

        with _lock:
            open_now = [q for q, f in _pending.get(project, {}).items() if not f.done()]
            if len(open_now) >= MAX_OPEN:
                return {"answered": False, "answer": (
                    f"{len(open_now)} questions are already waiting for this run, which is the "
                    "limit. Decide this one yourself, say in a Stage.note what you chose and why, "
                    "and carry on.")}

            _counter[project] = _counter.get(project, 0) + 1
            question_id = f"q{_counter[project]}"
            future: asyncio.Future = asyncio.get_running_loop().create_future()
            _pending.setdefault(project, {})[question_id] = future

        # Into the record before the wait, because the record *is* the transport: the page tails
        # director.jsonl and renders the card from this line. Publishing after the wait would ask a
        # question nobody could see.
        # **The attached text goes into the record with the question**, so the page shows what was put to the director
        # and a replay still shows it after the file has moved on.
        shown = {"attach": attached.path, "attachKind": attached.kind,
                 "document": attached.text} if attached else {}
        _write(log, timestamp, "question.open", id=question_id, text=asked,
               options=choices or None, multi=False, timeout=timeout, **shown)
        _logger.warning("polson ask: %s asked %s (%d option(s)%s)", project, question_id, len(choices),
                        f", with {attached.path}" if attached else "")

        waited = 0.0
        started = asyncio.get_running_loop().time()
        try:
            answer = await asyncio.wait_for(asyncio.shield(future), timeout=timeout)
            outcome, settled = "answered", True
        except (asyncio.TimeoutError, TimeoutError):
            answer, outcome, settled = None, "timeout", False
        except asyncio.CancelledError:
            _close(project, question_id)
            _write(log, timestamp, "question.closed", id=question_id, reason="cancelled")
            raise
        finally:
            waited = asyncio.get_running_loop().time() - started
            _close(project, question_id)

        # **Credited whichever way it went.** A question that timed out cost the agent the whole
        # wait and bought it nothing; billing that against the deadline as well would be the worst
        # of both.
        _credit(tool_context, waited)
        _write(log, timestamp, "question.closed", id=question_id, reason=outcome)

        unread = f" {attached.path} was not reviewed: go on from it as you wrote it." if attached else ""
        if not settled:
            return {"answered": False, "waitedSeconds": round(waited, 1), "answer": (
                f"No answer arrived within {timeout:.0f}s, so this question went unanswered.{unread} Choose "
                f"the direction you judge best, say in a Stage.note which one you chose and why, "
                f"and carry on. The wait was not charged against your deadline.")}

        # An edit is an answer even with nothing clicked or typed: the director said what they wanted in the file.
        changes, saved = _apply_edit(root, attached, answer.get("edited")) if attached else ("", False)
        if answer["skipped"] and not answer["text"] and not answer["selected"] and not changes:
            return {"answered": False, "waitedSeconds": round(waited, 1), "answer": (
                f"The director asked you to decide this one.{unread} Choose, say in a Stage.note which you "
                "chose and why, and carry on.")}

        # A click and a typed reply can both arrive: the page submits the text field alongside the
        # option button. Both are given, in that order, rather than one being dropped — the typed
        # line is usually a qualification of the click rather than an alternative to it.
        selected = [meant.get(s, s) for s in answer["selected"]]
        said = " ".join(part for part in (", ".join(selected), answer["text"]) if part)
        if changes:
            said = " ".join(part for part in (said, f"(The director edited {attached.path}.)") if part)
        _write(log, timestamp, "answer", id=question_id, text=said, edited=attached.path if changes else None)
        result = {"answered": True, "waitedSeconds": round(waited, 1), "answer": said}
        if attached:
            result["edited"] = bool(changes)
        if changes:
            result["changes"] = changes
            result["file"] = (f"{attached.path} now holds the director's version. Read it again and work from it; "
                              "where they changed something you chose, theirs stands." if saved else
                              f"Their version could not be written to {attached.path}, so make these changes to it "
                              "yourself before going on; where they changed something you chose, theirs stands.")
        return result

    return ask_director
# endregion


# region Implementation
@dataclass(frozen=True)
class Attachment:
    """A file put to the director with a question: its project-relative path, `text` or `image`, and the text."""

    path: str
    kind: str
    text: str | None = None


def _attachment(root: Path, attach: str) -> Attachment | str:
    """The file `attach` names, ready to show, or a sentence saying why it cannot be.

    Contained in the project like every other path the agent names: the record is shown to whoever opens the run page,
    so a path that walked out of the project would publish whatever it reached.
    """
    named = attach.strip().replace("\\", "/")
    home = root.resolve()
    try:
        path = (home / named).resolve()
    except (OSError, ValueError):
        return f"{named!r} is not a path in the project."
    if not path.is_relative_to(home):
        return f"{named!r} is outside the project, and only the project's own files can be shown."

    suffix = path.suffix.lower()
    if suffix not in TEXT_SUFFIXES + IMAGE_SUFFIXES:
        return (f"{named!r} cannot be shown: attach notes ({', '.join(TEXT_SUFFIXES)}) or a render "
                f"({', '.join(IMAGE_SUFFIXES)}).")
    if not path.is_file():
        return f"There is no file {named!r} in the project yet. Write it first."

    relative = path.relative_to(home).as_posix()
    if suffix in IMAGE_SUFFIXES:
        return Attachment(relative, "image")

    try:
        text = _lines(path.read_text(encoding="utf-8", errors="replace"))
    except OSError as exc:
        return f"{named!r} could not be read ({exc})."
    if len(text) > MAX_ATTACHED:
        return (f"{named!r} is {len(text):,} characters, and notes for review are at most {MAX_ATTACHED:,}: "
                "shorten it to what the director needs to read.")
    return Attachment(relative, "text", text)


def _apply_edit(root: Path, attached: Attachment, edited: str | None) -> tuple[str, bool]:
    """Writes the director's version of an attached text and returns `(diff, saved)`. `("", False)` when unchanged.

    **An emptied text is not an edit.** A cleared box is far likelier a slip than an instruction to delete the plan,
    and the cost of reading it as one is the plan.
    """
    if attached.kind != "text" or edited is None or not edited.strip():
        return "", False
    mine, theirs = attached.text or "", _lines(edited)
    if theirs.rstrip() == mine.rstrip():
        return "", False
    if not theirs.endswith("\n"):
        theirs += "\n"

    diff = "".join(difflib.unified_diff(mine.splitlines(True), theirs.splitlines(True),
                                        f"{attached.path} (yours)", f"{attached.path} (the director's)", n=1))
    if len(diff) > MAX_DIFF:
        diff = diff[:MAX_DIFF].rsplit("\n", 1)[0] + "\n… (more changes: the file holds them all)\n"
    try:
        (root.resolve() / attached.path).write_text(theirs, encoding="utf-8", newline="\n")
        return diff, True
    except OSError as exc:
        _logger.warning("polson ask: the director's edit to %s was not written (%s)", attached.path, exc)
        return diff, False


def _lines(text: str) -> str:
    """Text with `\\n` line ends. A browser's textarea sends `\\r\\n`, which would otherwise diff as every line changed."""
    return text.replace("\r\n", "\n").replace("\r", "\n")


def _clip(text: str, limit: int) -> str:
    """`text` in at most `limit` characters: cut at the last word that fits and marked with "…"."""
    if len(text) <= limit:
        return text
    head = text[:limit - 1]
    # A word boundary only if one is reasonably near the end; a single long token is cut where it is.
    if (space := head.rfind(" ")) >= limit // 2:
        head = head[:space]
    return head.rstrip(" ,;:—-") + "…"


def _settle(future: asyncio.Future, answer: dict[str, Any]) -> None:
    if not future.done():
        future.set_result(answer)


def _close(project: str, question_id: str) -> None:
    with _lock:
        _pending.get(project, {}).pop(question_id, None)


def _credit(tool_context: Any, seconds: float) -> None:
    """Gives the waiting time back to this invocation's clocks.

    Imported here rather than at module scope: `studio` builds the tool, so importing it at the top
    is a cycle. It is also optional — a test exercising the channel alone has no runtime to credit.
    """
    if seconds <= 0:
        return
    try:
        import studio
        studio.credit_wait(getattr(tool_context, "invocation_id", None),
                           getattr(tool_context, "agent_name", None), seconds)
    except Exception as exc:                                    # pragma: no cover - optional
        _logger.debug("polson ask: wait not credited (%s)", exc)


def _write(log: Any, timestamp: Any, kind: str, **fields: Any) -> None:
    """Appends to the record, never raising. A question that cannot be filed is still asked.

    `EventLog.append` already swallows its own failures for this reason; this guards the call around
    it, since a missing `events/` directory would otherwise take the run down from inside a tool.
    """
    try:
        log.append(kind, at=timestamp(), **{k: v for k, v in fields.items() if v is not None})
    except Exception as exc:
        _logger.debug("polson ask: %s not recorded (%s)", kind, exc)
# endregion
