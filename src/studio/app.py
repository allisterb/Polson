"""The studio, over HTTP.

Milestone 6, step 2a: enough of a server to watch a real run happen. A project is chosen, a run
starts, and its record streams to the browser as it is written. The brief form, the director's
answers and the sense-making curve come next; the shape they attach to is here.

Three rules from `CLAUDE.md` §4 govern this file, and two of them are already satisfied by things
that exist rather than by code here:

- **Artifacts are streamed as URLs, never as embedded bytes.** That is what makes a run replayable
  and a refresh survivable, and it is why `serve_artifact` exists at all.
- **Visitor text is untrusted input to an agent that holds tools.** It reaches an agent only through
  `create-project`, which sanitises it into `brief.md` — a file `project.load` never reads. The web
  layer does not get its own path to the agent, and step 2b will not give it one.
- **Concurrency and spend are capped**, in `Registry`.

The path containment in `serve_artifact` is the one genuinely dangerous thing here: it serves files
by a name a visitor supplies. It is written the way `ProjectPath.Resolve` is written on the .NET
side — resolve, then verify the result is still inside — and it has tests before it has a template.
"""

from __future__ import annotations

import hashlib
import json
import os
import re
from pathlib import Path
from typing import Any, AsyncIterator

from fastapi import FastAPI, Form, HTTPException, Request, Response
from fastapi.responses import (FileResponse, HTMLResponse, JSONResponse, PlainTextResponse,
                               RedirectResponse)
from fastapi.staticfiles import StaticFiles
from fastapi.templating import Jinja2Templates
import anyio
from starlette.concurrency import run_in_threadpool
from starlette.datastructures import MutableHeaders
from starlette.types import Send
from pygments import highlight
from pygments.formatters import HtmlFormatter
from pygments.lexers import JavascriptLexer, MarkdownLexer
from sse_starlette.sse import EventSourceResponse

try:
    from markdown_it import MarkdownIt
    from markdown_it.token import Token
except ImportError:  # Named in requirements.in; an environment installed before 2026-10-19 lacks it.
    MarkdownIt = Token = None

from orchestrator import csm
from orchestrator.events import read_events

from . import archive
from . import compare
from . import direction as direction_mod
from . import verification
from . import front
from . import projects
from . import observe as observe_mod
from .research import StreamFilter, is_research, research_executions
from .runs import DEFAULT_PROMPT, Registry, Run, StudioError

#: Where a page looks for projects to run. Overridden by the entry point.
DEFAULT_ROOT = Path.cwd()

TEMPLATES = Jinja2Templates(directory=str(Path(__file__).parent / "templates"))

#: Where a visitor can get the source of what they are using.
#:
#: Section 13 of the AGPL asks a modified version offered over a network to give the people using it
#: an opportunity to receive its corresponding source. That obligation belongs to whoever is running
#: the fork, not to us — so this is a setting rather than a hardcoded link, and honouring the licence
#: after a fork is one environment variable instead of an edit to a template nobody thinks to look at.
#:
#: Deliberately unlike `ApiKeys:GoogleAgentPlatform`, which has *no* environment override on purpose:
#: that one is read by both halves of the studio and an override honoured on one side would let them
#: disagree. This is read here and nowhere else.
SOURCE_URL = os.environ.get("POLSON_SOURCE_URL") or "https://github.com/allisterb/Polson"

# A global rather than a context entry, so a page added later cannot quietly ship without the offer.
TEMPLATES.env.globals["source_url"] = SOURCE_URL


class _Replaced(Exception):
    """The file being sent was replaced partway through."""


def _read_at(path: str | os.PathLike[str], offset: int, size: int) -> tuple[bytes, tuple[int, int, int]]:
    """`size` bytes from `offset`, and which file they came from, with the file open for this read only."""
    with open(path, "rb") as file:
        stat = os.fstat(file.fileno())
        file.seek(offset)
        return file.read(size), (stat.st_ino, stat.st_size, stat.st_mtime_ns)


class ReleasingFileResponse(FileResponse):
    """A `FileResponse` that has the file open only while it reads a chunk, never while it waits on the client.

    **Starlette's holds it open for the whole response**, and a browser that has buffered enough of a
    `<video>` stops reading and holds the response open indefinitely (`adk_agent/serve.py` measured 86 s).
    Windows will not replace a file that is open, so while the run page sat on a film every later
    `Motion.joinVideos(..., 'output.mp4')` failed "Access to the path is denied" — five times over several
    minutes in nightshift4 (2026-10-25), and the agent delivered `output_final.mp4` instead. Sharing delete
    is not enough: `File.Move` still gets error 5 on Windows 10.

    A file replaced mid-response ends it short, so the browser asks again and gets the new film rather
    than a splice of two. One range per response: a multi-range request is answered with the whole file,
    which HTTP allows and no `<video>` sends.
    """

    max_ranges = 1

    async def _send_body(self, send: Send, start: int, end: int | None) -> None:
        sent_from = None
        while end is None or start < end:
            size = self.chunk_size if end is None else min(self.chunk_size, end - start)
            chunk, source = await anyio.to_thread.run_sync(_read_at, self.path, start, size)
            if sent_from is not None and source != sent_from:
                raise _Replaced()
            sent_from = source
            start += len(chunk)
            if len(chunk) < size:
                break
            await send({"type": "http.response.body", "body": chunk, "more_body": True})
        else:
            chunk = b""
        await send({"type": "http.response.body", "body": chunk, "more_body": False})

    async def _handle_simple(self, send: Send, send_header_only: bool, send_pathsend: bool) -> None:
        await send({"type": "http.response.start", "status": self.status_code, "headers": self.raw_headers})
        if send_header_only:
            await send({"type": "http.response.body", "body": b"", "more_body": False})
            return
        try:
            await self._send_body(send, 0, None)
        except _Replaced:
            return

    async def _handle_single_range(self, send: Send, start: int, end: int, file_size: int,
                                   send_header_only: bool) -> None:
        headers = MutableHeaders(raw=list(self.raw_headers))
        headers["content-range"] = f"bytes {start}-{end - 1}/{file_size}"
        headers["content-length"] = str(end - start)
        await send({"type": "http.response.start", "status": 206, "headers": headers.raw})
        if send_header_only:
            await send({"type": "http.response.body", "body": b"", "more_body": False})
            return
        try:
            await self._send_body(send, start, end)
        except _Replaced:
            return


def asset_version(*names: str) -> str:
    """A token that changes when the stylesheet does, for the `?v=` on its URL.

    **The bug this fixes wasted a reader's time before it was found.** `/static` is served by
    `StaticFiles`, which sets an ETag and a Last-Modified and *no* `Cache-Control` — so a browser
    applies heuristic caching and may hold a stylesheet for hours. After a deploy that adds a rule,
    the page then renders new markup against old CSS: the deliverables panel came back with the
    generic `button` styling on its format controls, complete with that rule's `margin-top`, which
    reads exactly like a layout bug in code that is in fact correct. A stale stylesheet does not look
    like a stale stylesheet; it looks like your CSS not working.

    Content rather than mtime, because a container image's file timestamps are a property of the
    build rather than of the file: two builds of the same stylesheet should not bust the cache, and
    the same mtime on changed content must not fail to.
    """
    digest = hashlib.sha256()
    for name in names or ("studio.css",):
        try:
            digest.update((Path(__file__).parent / "static" / name).read_bytes())
        except OSError:
            return "0"
    return digest.hexdigest()[:12]


# Read once at import: the file does not change under a running server, and hashing it per request
# would be a file read on every page for a value that cannot have moved.
TEMPLATES.env.globals["asset_version"] = asset_version("studio.css", "record.js")

# The user-facing pages load three files of their own; one token covers all of them.
TEMPLATES.env.globals["front_version"] = asset_version("polson.css", "front.css", "front.js", "record.js")

#: Line numbers because the record refers to scripts by path and a reader refers to them by line.
FORMATTER = HtmlFormatter(style="friendly", cssclass="code", linenos="table", lineanchors="L")

#: What a render can produce, and therefore the whole of what the artifact route will serve.
#:
#: `outFile` writes webp, png or jpeg; `outSvg` writes svg; `saveVideo` writes mp4 or webm; `outPdf` writes
#: pdf. Nothing else is an artifact, so nothing else is reachable by a visitor-supplied name — see
#: `serve_artifact`, which resolves against the project root rather than a single directory and needs this
#: to keep that boundary narrow. The spoken lines in `audio/` are deliberately not here: the film carries them.
ARTIFACT_SUFFIXES = frozenset({".webp", ".png", ".jpg", ".jpeg", ".svg", ".mp4", ".webm", ".pdf"})

#: Suffixes served only when the run record says the engine wrote that very file.
#:
#: **A suffix is not enough for a PDF**, because a PDF is the commonest thing a director supplies: a
#: client's report under `documents/` for `Documents.ask` to read. Every other suffix above is something
#: only a render produces in practice; this one is not. So a PDF is served when a `render` event in the
#: project's `server.jsonl` names exactly that path with format `pdf` — which only `outPdf` writes, after
#: the engine's own containment — and refused otherwise, however it got there.
RECORDED_ONLY_SUFFIXES = frozenset({".pdf"})

#: Folders of the director's own material, never served by any route whatever the suffix.
#:
#: `documents/` holds supplied files — PDFs, and images too, since `Documents.ask` reads `.png`, `.jpg`
#: and `.webp`. The deliverables route keeps it out by having no path parameter; the artifact route has
#: one, so it says so explicitly. Until 2026-10-16 it did not, and a supplied photograph at
#: `documents/x.jpg` was reachable by name.
PRIVATE_FOLDERS = frozenset({"documents"})

#: Prose, so no line numbers. A drawing script is cited by line and a report is not.
PROSE = HtmlFormatter(style="friendly", cssclass="code")


def _link_opens_apart(self, tokens, idx, options, env):
    """A link in a document opens in its own tab, so following it does not lose the page it was read on."""
    tokens[idx].attrSet("target", "_blank")
    tokens[idx].attrSet("rel", "noopener noreferrer")
    return self.renderToken(tokens, idx, options, env)


#: A render named in a document's prose: `artifacts/03_matrix_a.png`, `output.webp`, `05_sheet_a.png`. Not inside
#: a URL or a longer path; whether it is linked is decided by `artifact_ref`, so a near miss is left as text.
ARTIFACT_MENTION = re.compile(r"(?<![\w/.:-])((?:[\w-]+/)*[\w-][\w.-]*\.(?:webp|png|jpe?g|svg|mp4|webm|pdf))(?![\w/-])", re.I)


def _link_artifacts(state) -> None:
    """Makes each render a document mentions a link the reading panel opens in place (`data-artifact`).

    The agent writes the path as the project knows it, in backticks or not; the studio, which knows where the run
    is served, turns it into a link. No href is written here: the page builds it from its own base and run, the
    same way it builds every other artifact URL, so the fragment does not need to know where it will be shown.
    """
    resolve = state.env.get("artifact") if isinstance(state.env, dict) else None
    if resolve is None:
        return
    for block in state.tokens:
        if block.type != "inline" or not block.children:
            continue
        out, depth = [], 0
        for tok in block.children:
            depth += tok.type == "link_open"
            depth -= tok.type == "link_close"
            if depth or tok.type not in ("text", "code_inline"):
                out.append(tok)
                continue
            if tok.type == "code_inline":
                ref = tok.content.strip()
                path = resolve(ref) if ARTIFACT_MENTION.fullmatch(ref) else None
                out += _artifact_link(path, [tok]) if path else [tok]
                continue
            pos = 0
            for m in ARTIFACT_MENTION.finditer(tok.content):
                if (path := resolve(m.group(1))) is None:
                    continue
                if m.start() > pos:
                    out.append(_text(tok.content[pos:m.start()]))
                out += _artifact_link(path, [_text(m.group(1))])
                pos = m.end()
            if pos == 0:
                out.append(tok)
            elif pos < len(tok.content):
                out.append(_text(tok.content[pos:]))
        block.children = out


def _text(content: str):
    tok = Token("text", "", 0)
    tok.content = content
    return tok


def _artifact_link(path: str, inner: list) -> list:
    opening = Token("link_open", "a", 1)
    opening.attrs = {"class": "fr-artifact-link", "data-artifact": path}
    return [opening, *inner, Token("link_close", "a", -1)]


#: A delivered Markdown document as HTML, for the client page's reading panel.
#:
#: CommonMark plus tables and strikethrough, which is what the agents write. **Raw HTML is off**, and that
#: is the security property rather than a style choice: these documents are agent-written, and the ones on
#: disk already say `<shout>` and `<text>` in prose about markup, so markup must arrive as text. markdown-it
#: refuses `javascript:`, `vbscript:`, `file:` and `data:` links itself. **Images are off** because an image
#: is a fetch the reader's browser makes on the document's say-so, to any host the agent named.
MARKDOWN = None if MarkdownIt is None else (
    MarkdownIt("commonmark", {"html": False}).enable(["table", "strikethrough"]).disable("image"))
if MARKDOWN is not None:
    MARKDOWN.add_render_rule("link_open", _link_opens_apart)
    MARKDOWN.core.ruler.push("artifact_links", _link_artifacts)

#: What a run *delivers*, as opposed to what it rendered: the documents beside the picture.
#:
#: **Exact filenames rather than a suffix rule, and that is the whole of the boundary here.** The
#: project root is not a deliverables folder — it also holds `GEMINI.md`, which is 75 KB of the
#: studio's own workflow instructions, plus `project.json`, `agent.config.json` and `.agents/`. A
#: `.md` rule would serve the first and read as a deliverable to anyone who found it; a broader one
#: reaches configuration. The image route next door needs containment *plus* a suffix allowlist
#: because it resolves a visitor-supplied path; this needs neither, because a deliverable has no path
#: to resolve.
#:
#: **`documents/` is the case this shape exists to make unreachable.** That folder is the director's
#: own supplied material — a client's unpublished figures, whatever they attached to the brief — and
#: it must never be served to a visitor. Declaring the route with `{name}` rather than `{name:path}`
#: means a name carrying a separator does not match the route at all, so `documents/anything.md` is
#: refused by the router before a handler sees it. That is a stronger guarantee than a check we could
#: forget to write.
#:
#: The names are taken from what the workflows actually ask for, counted across
#: `src/Polson.CLI/ProjectTemplate/*/instructions.md` rather than guessed: `brief.md` and
#: `findings.md` are asked for by every workflow, `artwork.js` by most, and the remaining four by one
#: or two each. A workflow that names a new one has to be added here — deliberately, since the point
#: is that this list is closed.
#:
#: Ordered for reading rather than alphabetically: what was asked, what was made, then what it is
#: worth. That is the order a judge wants them in, and the page shows them in the order given.
DELIVERABLES: tuple[tuple[str, str, str], ...] = (
    ("brief.md", "Brief", "the commission, as the agent received it"),
    # An autonomous run's interview, deferred (`_shared/auto.md`): the questions it would have asked the client, what it
    # decided in their place, and what would change. Beside the brief, because it is the brief's other half.
    ("questions.md", "Questions", "the questions the studio would have asked you, what it decided instead, and what would change"),
    # The mind map's outline (Manual 29 §2a): the brief's associations, and each audience's, measured or assumed. Before
    # the concepts, because it is where their trails start.
    ("mindmap.md", "Mind map", "the brief mapped: its associations, and each audience's, with which were measured and which assumed"),
    # The concept presentation (Manual 29 §8): the ideas weighed before any was made, each with its evidence and its
    # drawbacks, and the recommendation. After the brief, because it is the step between what was asked and what was made.
    ("concepts.md", "Concepts", "the concepts weighed, each with its evidence and drawbacks, and why one was chosen"),
    # The plan review's (`--review`, `_shared/review.md`): the plan put to the director before the work, as they
    # approved or edited it and as the work then kept it. After the concepts, because it is the plan they led to.
    ("producer_notes.md", "Producer notes", "the plan, beat by beat, as put to you before the work and as you left it"),
    # A motion run's story in words and its creative borders (Manual 25 §13b–c), read before the film.
    ("treatment.md", "Treatment", "the film's story in words, as the client reads it before seeing anything"),
    ("dos.md", "Dos and don'ts", "the creative borders: what belongs in the film and what does not, and which were measured"),
    # The poster workflow's: every visual choice and the evidence it rests on, Qloo or research. Second,
    # because it is what a judge of a taste-grounded poster reads straight after the brief.
    ("direction.md", "Direction", "why it looks like this: every choice and the evidence behind it"),
    # A lesson's companion for the teacher (`type.lesson.md`, motion and vector_infographic): the answer key with pages,
    # each question's start time, and what to check. Beside the direction, since it is the other document a teacher reads.
    ("teacher_notes.md", "Teacher's notes", "each question's answer from the material with its page, where to pause, and what to check"),
    ("artwork.js", "Drawing script", "the drawing itself, as code"),
    ("motion.js", "Film script", "the film itself, as code: every layer and key"),
    # The poster workflow's script, named in its instructions since its kit of parts went in (Manual 30 §3).
    ("poster.js", "Poster script", "the poster itself, as code: its kit of parts and every element"),
    # The same file under the motion workflow's name before 2026-10-25, so a run made then still shows its source.
    ("trailer.js", "Film script", "the film itself, as code: every layer and key"),
    ("plan.md", "Plan", "the explainer's scenes, every formula in them and what checked it"),
    ("explainer.js", "Explainer script", "the explainer itself, as code: every equation, graph and key"),
    ("accuracy.md", "Accuracy", "what was checked against a source, and what could not be"),
    ("findings.md", "Findings", "the agent's own account of friction, gaps and surprise"),
    ("critique_log.md", "Critique log", "the studio's critique of its own passes"),
    ("materials.md", "Materials", "the materials requisitioned, and what each was for"),
    ("turns.md", "Turns", "the turn-by-turn record the drawing workflow keeps"),
    ("sketch.md", "Sketch", "the scene in verbs, and every check the sketch was held to"),
    ("animation.md", "Animation", "the dialogue and its timing, the beats in frames, the keys, and every check the motion was held to"),
)

#: The same list as a set, for the membership test the route makes.
DELIVERABLE_NAMES = frozenset(name for name, _, _ in DELIVERABLES)


def base(request: Request) -> str:
    """The prefix this app is mounted under, or "" when it is the whole server.

    **Every absolute path the pages emit has to carry this**, because the studio is served two ways
    and only one of them is at the root. Standalone it is `""` and nothing changes; mounted on the
    ADK runtime at `/studio` it is that prefix, and without it the stylesheet, the live event stream
    and every artifact `src` resolve one level too high and 404 — a page that renders and is inert,
    which is the failure mode hardest to notice from a status code.

    Starlette sets `root_path` on a mounted sub-application, so this is read rather than configured;
    a setting would be one more thing that can disagree with where the app actually is.
    """
    return request.scope.get("root_path", "")


def console_app(apps: Path | None, project: str) -> str | None:
    """The console app for `project`, or `None` when there is not one to link to.

    A name rather than a boolean, so the template has nothing to reassemble. `Path(project).name`
    is the containment: the value reaches this from a run's own project id, which is a directory
    name — but this builds a filesystem path and then a URL from it, and a check written here costs
    a line where a check omitted here is the kind that is noticed later.
    """
    if not apps or not project or Path(project).name != project:
        return None
    try:
        return project if (apps / project).is_dir() else None
    except OSError:
        # A name the filesystem itself rejects is simply not an app. Refusing to render the whole
        # run page over a link that would have been omitted anyway is the wrong trade.
        return None


def create_app(root: Path | None = None, registry: Registry | None = None,
               observe_only: bool = False, create_at: str | None = None,
               console_at: str | None = None, console_apps: Path | None = None,
               commissioner: Any = None) -> FastAPI:
    """Builds the app. Takes its collaborators so a test can supply its own.

    `observe_only` is for a host that can read a record but not drive one — the ADK runtime, whose
    environment deliberately does not ship the Antigravity SDK this studio drives with. **It changes
    what the page offers, not only what the routes accept**: a form that cannot work is worse than a
    missing one, because a visitor fills it in before finding out. `create_at` is where projects are
    made instead, and is shown in its place.

    `console_at` is the agent console this studio is mounted beside, or `None` where there is none —
    which is every local checkout, and is why it is passed in rather than assumed. **Root-relative,
    not `base`-relative**: the studio lives at `/studio` and the console is its sibling on the parent
    app, so prefixing it would point at a page inside the studio that does not exist.

    `console_apps` is the directory whose child names are that console's app names, and it is what
    makes the per-run deep link honest. **A project is not always an app.** `archive.restore` fetches
    a project directory back from storage and writes no app package, so on the ADK runtime every
    recovered project — which is most of what a visitor opens — has a run page and no app behind it.
    Linking to `?app=<name>` regardless would send exactly those visitors to a console opening an app
    that is not there. Only the directory knows, so the directory is asked.

    `commissioner` is how an `observe_only` host makes work after all: the ADK runtime passes one
    (`adk_agent.intake.Commissioner`), and the client composer then commissions through it instead of
    refusing. It offers `types(workflow)`, `free_name(title)` and `async commission(...)`, and refuses with
    an exception carrying `status`. Passed in rather than imported, so this package never imports the ADK.
    """
    app = FastAPI(title="Polson Studio", docs_url=None, redoc_url=None)
    app.state.root = Path(root or DEFAULT_ROOT).resolve()
    app.state.registry = registry or Registry()
    app.state.observe_only = observe_only
    app.state.create_at = create_at
    app.state.commissioner = commissioner
    if commissioner is not None and callable(getattr(commissioner, "running", None)):
        app.state.registry.in_flight = commissioner.running
    app.state.console_at = console_at
    app.state.console_apps = Path(console_apps).resolve() if console_apps else None

    # The stylesheet, and nothing else. Serving a directory of our own files needs no containment
    # check because no visitor-supplied name reaches it — unlike the artifact route below.
    app.mount("/static", StaticFiles(directory=str(Path(__file__).parent / "static")), name="static")

    # region Pages
    @app.get("/", response_class=HTMLResponse)
    async def index(request: Request) -> Any:
        return TEMPLATES.TemplateResponse(request, "index.html", {
            "base": base(request),
            "root": app.state.root,
            "projects": discover(app.state.root),
            # Archived runs whose directory is no longer here. Usually empty, and never empty for
            # the reason that matters: a Cloud Run instance is replaced and takes the projects with
            # it, so this is the only route back to work that was already done and paid for.
            "archived": archive.restorable(app.state.root),
            "runs": [r.summary() for r in app.state.registry.runs],
            "active": (a := app.state.registry.active) and a.id,
            "workflows": projects.WORKFLOWS,
            "all_types": projects.ALL_TYPES,
            "form": {},
            "observe_only": app.state.observe_only,
            "create_at": app.state.create_at,
            "console_at": app.state.console_at,
        })

    @app.post("/runs")
    async def start(request: Request, project: str = Form(...), prompt: str = Form(""),
                    fresh: str = Form("")) -> Any:
        """Starts a run against a project already on disk.

        `fresh` starts a new session rather than continuing the recorded one. Continuing is the
        default because it is what carrying on with a piece means — but it is also the way to waste a
        turn, so `Registry.start` refuses to continue a session with nothing new to say.
        """
        try:
            chosen = contain(app.state.root, project)
        except StudioError as exc:
            return refuse(request, str(exc))

        try:
            run = await app.state.registry.start(chosen, prompt, resume=not fresh)
        except StudioError as exc:
            return refuse(request, str(exc))

        return RedirectResponse(f"{base(request)}/runs/{run.id}", status_code=303)

    @app.post("/projects")
    async def make(request: Request,
                   name: str = Form(...),
                   workflow: str = Form("logo"),
                   kind: str = Form(""),
                   brief: str = Form(""),
                   start_now: str = Form("")) -> Any:
        """Turns a brief into a project, and optionally starts it.

        The brief is never held here and never reaches an agent from here: `create` hands it to the
        CLI as a file, which sanitises it into the project's own `brief.md`. `project.load` does not
        read that file, and the agent reaches it only by reference from its instructions — so the
        boundary between "instructions we wrote" and "text a stranger typed" stays a file boundary.
        """
        try:
            made = await projects.create(app.state.root, name.strip(), workflow, kind.strip(), brief)
        except StudioError as exc:
            return refuse(request, str(exc), form={"name": name, "workflow": workflow,
                                                   "kind": kind, "brief": brief})

        if not start_now:
            return RedirectResponse(f"{base(request)}/", status_code=303)

        try:
            # A project made moments ago has no session to continue, so this is the opening
            # instruction and Registry will supply it.
            run = await app.state.registry.start(made, "")
        except StudioError as exc:
            # The project exists either way; only the run was refused, and saying so is the
            # difference between "try again later" and "your brief is gone".
            return refuse(request, f"Project '{made.name}' was created, but the run was not started: {exc}")

        return RedirectResponse(f"{base(request)}/runs/{run.id}", status_code=303)

    @app.post("/observe")
    async def watch(request: Request, project: str = Form(...)) -> Any:
        """Watches a project someone else is driving, in Claude Code or Claude Desktop.

        Not a run: nothing is started and nothing is spent. The record is already being written —
        the MCP server writes `server.jsonl` whoever drives it, and the `preserve-chatlog` hook
        preserves the conversation — so this only puts a reader on it. See `studio.observe`.
        """
        try:
            chosen = contain(app.state.root, project)

            # **Restore before observing, not instead of it.** A project that vanished with its
            # instance is exactly the one someone is trying to open, and the alternative is a
            # refusal naming a directory that used to exist. Only when it is genuinely absent: a
            # project on disk is never overwritten by an older copy of itself.
            if not (chosen / "project.json").is_file() and archive.available():
                chosen = await run_in_threadpool(archive.restore, chosen.name, app.state.root)

            run = await observe_mod.observe(app.state.registry, chosen)
        except archive.ArchiveError as exc:
            return refuse(request, str(exc))
        except StudioError as exc:
            return refuse(request, str(exc))

        return RedirectResponse(f"{base(request)}/runs/{run.id}", status_code=303)

    @app.get("/runs/{run_id}", response_class=HTMLResponse)
    async def show(request: Request, run_id: str) -> Any:
        run = found(app.state.registry, run_id)
        summary = run.summary()
        return TEMPLATES.TemplateResponse(request, "run.html", {
            "run": summary,
            "base": base(request),
            "console_at": app.state.console_at,
            "console_app": console_app(app.state.console_apps, summary["project"]),
        })
    # endregion

    # region Stream
    @app.get("/runs/{run_id}/events")
    async def events(run_id: str) -> EventSourceResponse:
        """The run's record, as it is written.

        Replay first, then the live tail, from one subscription — so a browser that refreshes gets
        the whole run rather than whatever happens next.
        """
        run = found(app.state.registry, run_id)

        async def stream() -> AsyncIterator[dict[str, str]]:
            subscription = run.attach()
            research = StreamFilter()
            try:
                async for event in subscription:
                    # A research render never reaches the page, which draws every render it is sent: a sheet
                    # of other people's posters would otherwise be shown as "the latest render" (research.py).
                    if not research.keep(event):
                        continue
                    yield {"event": event.get("type", "event"), "data": json.dumps(event)}
            finally:
                subscription.close()

            # The stream ends when the broker closes, which is after the run's last event has been
            # delivered. Saying so lets the page stop reconnecting.
            yield {"event": "run.closed", "data": json.dumps(run.summary())}

        return EventSourceResponse(stream())

    @app.get("/runs/{run_id}/curve")
    async def curve(run_id: str) -> JSONResponse:
        """The run coded as creative sense-making. See `docs/creative-sense-making.md`.

        Scoped to this run by `run.since`, for the same reason the tailer skips what is already in
        `server.jsonl`: the event files belong to the project and outlive any one run. This is a run
        page, so the trace and the curve have to be readings of the same events.
        """
        run = found(app.state.registry, run_id)
        coded = csm.read(run.project, since=run.since)
        return JSONResponse({"summary": coded.summary(), "trace": coded.trace})
    # endregion

    # region The director
    @app.post("/runs/{run_id}/answer")
    async def answer(run_id: str,
                     question: str = Form(...),
                     text: str = Form(""),
                     option: str = Form(""),
                     skip: str = Form(""),
                     edited: str = Form(""),
                     document: str = Form("")) -> JSONResponse:
        """Answers a question the agent asked.

        `edited` with `document` carries the director's version of a text put with the question (`attach`, the plan
        review). Only then is it passed on: the Antigravity director takes no such field, and none of its questions
        carries a file.

        A refusal here is `409`, not `404`: the question existed, and it has been settled — usually
        because it timed out while nobody was looking, or another watcher answered first. Telling
        those apart from a wrong id is what stops a page retrying forever.
        """
        run = found(app.state.registry, run_id)

        reply: dict[str, Any] = {"skipped": bool(skip)}
        if option:
            reply["selected"] = [option]
        if text.strip():
            reply["text"] = text
        if edited and document.strip():
            if len(document) > MAX_EDITED:
                raise HTTPException(status_code=413, detail=f"That edit is over {MAX_EDITED:,} characters.")
            reply["edited"] = document

        if not run.answer(question, **reply):
            raise HTTPException(
                status_code=409,
                detail="That question is already settled — it may have timed out, or been answered "
                       "in another window.")

        return JSONResponse({"answered": question})

    @app.post("/runs/{run_id}/say")
    async def say(run_id: str, text: str = Form(...)) -> JSONResponse:
        """The director interrupting a turn already under way.

        Not an answer to anything: the agent did not ask. Under the enactive account this is a
        contribution rather than a correction — a disruption that opens directions the agent would
        not have reached — so it goes into the record as one.
        """
        run = found(app.state.registry, run_id)

        if not run.live:
            raise HTTPException(status_code=409, detail="That run has finished; nothing is listening.")

        if len(text) > MAX_INTERJECTION:
            raise HTTPException(
                status_code=413,
                detail=f"That is {len(text)} characters; an interjection is capped at "
                       f"{MAX_INTERJECTION}. Longer direction belongs in a brief.")

        if not run.say(text):
            raise HTTPException(status_code=400, detail="Nothing to say.")

        return JSONResponse({"said": text.strip()[:200]})
    # endregion

    # region Files
    @app.get("/runs/{run_id}/scripts/{name:path}", response_class=HTMLResponse)
    async def serve_script(run_id: str, name: str) -> HTMLResponse:
        """One executed script, highlighted, as a fragment the page drops into a panel.

        This is the half of a Polson run that a rendered image cannot carry. A bitmap records what
        the canvas ended up looking like; the script records *why* — the golden section the mast was
        placed on, the scale the bars were measured against, the direction that was tried and
        abandoned in a comment. Serving it beside the render is what makes the trace legible as
        reasoning rather than as progress.
        """
        run = found(app.state.registry, run_id)

        try:
            path = contain(run.scripts, name)
        except StudioError as exc:
            raise HTTPException(status_code=404, detail=str(exc)) from exc

        if not path.is_file():
            raise HTTPException(status_code=404, detail=f"no such script: {name}")

        source = path.read_text(encoding="utf-8", errors="replace")
        return HTMLResponse(highlight(source, JavascriptLexer(), FORMATTER))

    @app.get("/code.css")
    async def code_css() -> Response:
        """Pygments' own styles, generated rather than checked in so they cannot drift from it."""
        return Response(FORMATTER.get_style_defs(".code"), media_type="text/css",
                        headers={"Cache-Control": "max-age=3600"})

    @app.get("/runs/{run_id}/artifact/{name:path}")
    async def serve_artifact(run_id: str, name: str) -> ReleasingFileResponse:
        """A render, by the project-relative path the record names it by.

        **Project-relative, not `artifacts/`-relative**, and the difference is a real bug rather than
        a tidying. A render event carries whatever `outFile` was given, and a workflow's final
        delivery is conventionally written to the project root — `output.webp` beside `output.svg`.
        Resolving every name under `artifacts/` therefore served the staged renders (whose names
        happen to begin `artifacts/`, matching the old route segment by coincidence) and 404'd the
        finished picture. The page showed a caption with no image under it, which reads as a broken
        render rather than as a missing route.

        Widening the root widens what a visitor-supplied name can reach, so the suffix allowlist is
        what keeps the boundary meaningful: containment says *inside the project*, and the allowlist
        says *and it is an image*. Without the second, this route would serve `brief.md`,
        `project.json` and `.agents/settings.json` — a project's whole configuration — to anyone who
        guessed the name.
        """
        run = found(app.state.registry, run_id)
        path = artifact_file(run, name)
        if path is None:
            raise HTTPException(status_code=404, detail=f"not an artifact: {name}")

        if path.suffix.lower() == ".pdf":
            # Inline, so a click opens it in the browser's viewer; named, so saving it keeps the name.
            return ReleasingFileResponse(path, media_type="application/pdf",
                                         headers={"Content-Disposition": f'inline; filename="{path.name}"',
                                                  "X-Content-Type-Options": "nosniff"})
        # Released between chunks: the agent may be about to write this very file again.
        return ReleasingFileResponse(path)

    @app.get("/runs/{run_id}/deliverables")
    async def deliverables(run_id: str) -> JSONResponse:
        """Which documents this run has actually produced, in reading order.

        **A listing rather than a set of names the page hardcodes**, because the names differ per
        workflow: `accuracy.md` is the vector-infographic audit, `critique_log.md` is the comic
        studio's, `turns.md` is the drawing workflow's, and no run writes all seven. A page that
        guessed would either show dead links for six of them or show none of the workflow-specific
        ones, and the workflow-specific one is usually the interesting document.

        It is also a listing rather than a bundle: the sizes let the page say what it is offering
        before a visitor spends a request on it, and a document the agent has not written yet is
        simply absent rather than a link that 404s. That distinction matters mid-run — these appear
        as the work proceeds, and `findings.md` is conventionally written last.

        Free, and it reads no contents. `Documents.list()` on the SDK side makes the same split for
        the same reason: finding out what exists must not cost what reading it costs.
        """
        run = found(app.state.registry, run_id)

        written = []

        # The picture first, because it is the work. Everything under it is what the studio *says*
        # about the work, which is worth less to a reader who has not yet seen it.
        pieces = final_renders(run)
        # A sheet the workflow names (`SHEETS`) after the piece, unless it is the piece: a run with no `final` shows its
        # sheet as the piece, and once is enough.
        # Only a piece under the workflow's own name: an older logo run with no `final` falls back to its board, which is
        # not the mark.
        if ((named := PIECE_TITLES.get(run.project.workflow)) and len(pieces) == 1
                and pieces[0].get("name") in PIECE_STEMS):
            pieces = [{**pieces[0], "title": named[0], "what": named[1]}]
        shown = {f["path"] for p in pieces for f in p["formats"]}
        for stem, title, what in SHEETS.get(run.project.workflow, ()):
            sheet = final_render(run, only=lambda artifact, s=stem: Path(artifact).stem == s)
            if sheet and not shown & {f["path"] for f in sheet["formats"]}:
                pieces = [*pieces, {**sheet, "title": title, "what": what}]
        if run.project.workflow in MOCKUPS:
            pieces = [*pieces, *mockups(run)]
        written.extend(pieces)

        for name, title, what in DELIVERABLES:
            try:
                path = contain(run.project.root, name)
            except StudioError:
                # Unreachable for a bare filename, and kept anyway: `contain` resolves before it
                # verifies, so this is also what catches a symlink pointing out of the project.
                continue
            if not path.is_file():
                continue
            entry: dict[str, Any] = {"kind": "document", "name": name, "title": title, "what": what,
                                     "bytes": path.stat().st_size}
            # The direction also feeds a panel of its own (`/why`). Said here, so the page asks the listing which
            # document that is rather than naming one in its code.
            if name == "direction.md":
                entry["panel"] = "why"
            written.append(entry)

        # The run's checks as the record has them, failures and fixes included: written by the studio, never read from a
        # file the agent could have written (`studio.verification`).
        events = read_events(run.project.server_events)
        if (checked := verification.document(events, run.since)) is not None:
            written.append({"kind": "document", "name": verification.NAME, "title": verification.TITLE,
                            "what": verification.WHAT, "bytes": len(checked.encode("utf-8"))})

        # The books the run set (`Stage.book`), which are not the piece: a motion run's pitch and process book. Last,
        # as they are written last, from the documents above.
        written.extend(books(run, {f["path"] for p in pieces for f in p["formats"]}))

        # The audiences' films side by side in one file, when it has been made from these very films; `comparable` says
        # the page may offer to make it.
        films = compare.films(Path(run.project.root), pieces, front.read_request(Path(run.project.root)).get("audiences") or [])
        # Checks still failing, shown beside the finished work so a failure the agent left out of its report is not left
        # out of the page too (`verification.unresolved`), and the brief's supplied pictures it never placed.
        try:
            brief = (Path(run.project.root) / "brief.md").read_text(encoding="utf-8", errors="replace")
        except OSError:
            brief = ""
        return JSONResponse({"deliverables": written, "comparable": bool(films),
                             "comparison": compare.current(Path(run.project.root), films) if films else None,
                             "unresolved": verification.unresolved(events, run.since)
                                           + verification.unplaced(events, brief, run.since)})

    @app.post("/runs/{run_id}/comparison")
    async def make_comparison(run_id: str) -> JSONResponse:
        """Makes the audiences' films into one MP4 side by side, or returns the one already made from them."""
        run = found(app.state.registry, run_id)
        root = Path(run.project.root)
        films = compare.films(root, final_renders(run), front.read_request(root).get("audiences") or [])
        if not films:
            raise HTTPException(status_code=409, detail="This run has no films for several audiences to set side by side.")
        try:
            return JSONResponse(await compare.build(root, films))
        except StudioError as exc:
            raise HTTPException(status_code=422, detail=str(exc)) from exc

    @app.get("/runs/{run_id}/deliverables/{name}")
    async def serve_deliverable(run_id: str, name: str, raw: int = 0, rendered: int = 0) -> Response:
        """One delivered document, highlighted, as a fragment the page drops into the overlay.

        This is the half of a finished run that neither the render nor the trace carries. The render
        is what the work looks like and the trace is how it got there; these are what the studio
        *says about it* — which figure came from which source, what the brief asked for that could
        not be done, where the agent found the environment wanting. A run whose documents are on disk
        and unreachable from the page has done the work and not delivered it.

        **The exact-name check below is what refuses everything; `{name}` rather than `{name:path}`
        is a second guard behind it, and neither is redundant.** The check alone already refuses
        `documents/brief.md`, because that string is not one of the seven names — verified by
        mutating this route to `{name:path}` and finding the tests still passed. What the bare
        parameter adds is that the refusal does not depend on the *shape* of the check: widen the
        list to a suffix rule some day, as the artifact route next door already is, and a path
        parameter would immediately reach `documents/` while this one still cannot route to it.

        Worth saying plainly because the tempting version of this comment is the one that was written
        first, claiming the route shape is what keeps the director's material private. It is not, and
        a guard credited with work it does not do is the kind that gets removed as decoration.
        """
        run = found(app.state.registry, run_id)

        if name == verification.NAME:
            # Made from the record on every request, never read from disk: a `verification.md` the agent wrote is not this.
            made = verification.document(read_events(run.project.server_events), run.since)
            if made is None:
                raise HTTPException(status_code=404, detail="this run recorded no checks")
            source = made
        else:
            source = deliverable_text(run, name)
        code = name.endswith(".js")

        # `?raw=1` is what a *shared* link needs to be. The page fetches the highlighted fragment for
        # its overlay, which is right there and useless anywhere else: pasted into a chat or a
        # submission it opens as unstyled markup with no page around it. The raw form is the document
        # itself — readable in a browser, saveable, and diffable — so that is what the row links to
        # and what "copy link" copies.
        if raw:
            return PlainTextResponse(source, media_type="text/plain; charset=utf-8",
                                     headers={"Content-Disposition": f'inline; filename="{name}"'})

        # `?rendered=1` is the client page's reading panel: a Markdown document as a document, tables and all.
        # The developer page's overlay keeps the highlighted source, where the marks themselves are the point.
        if rendered and not code:
            if MARKDOWN is None:
                raise HTTPException(status_code=501, detail="markdown-it-py is not installed in this environment; "
                                                            "see src/studio/requirements.in")
            # A render the document names becomes a link the panel opens in place, if this run serves that file.
            return HTMLResponse(MARKDOWN.render(source, {"artifact": lambda ref: artifact_ref(run, ref)}))

        return HTMLResponse(highlight(source, JavascriptLexer() if code else MarkdownLexer(),
                                      FORMATTER if code else PROSE))

    @app.get("/runs/{run_id}/why")
    async def why(run_id: str) -> JSONResponse:
        """*Why it looks like this*: `direction.md` as choices beside their evidence, with the Taste queries cited.

        The poster workflow's argument is that every visual choice rests on evidence, and this is where a judge
        checks it without reading Markdown tables. Read from the one fixed name, `direction.md`, through the same
        containment as every deliverable; a run without one is a 404 and the page shows no panel. The Taste
        queries come from this run's own record, so a `t5` in a row opens the request that produced it — the
        Qloo request line, never the key, which the server never records.
        """
        run = found(app.state.registry, run_id)
        try:
            path = contain(run.project.root, "direction.md")
        except StudioError as exc:
            raise HTTPException(status_code=404, detail=str(exc)) from exc
        if not path.is_file():
            raise HTTPException(status_code=404, detail="not written yet: direction.md")

        text = path.read_text(encoding="utf-8", errors="replace")
        events = read_events(run.project.server_events)
        return JSONResponse(direction_mod.explain(text, events, run.since))
    # endregion

    # The same studio in a client's terms: /home, /workflows, /compose, /requests. See `studio.front`.
    front.install(app, TEMPLATES, base, contain)

    return app


#: An interjection is a sentence, not a brief. Longer direction belongs in the brief, which is
#: sanitised on the way in; this reaches a running agent directly, so it stays short.
MAX_INTERJECTION = 2000

#: The longest edit of a reviewed text that is taken: twice what the agent may attach (`adk_agent.ask.MAX_ATTACHED`), so
#: a director can add to the notes but not paste a book into a running agent's working file.
MAX_EDITED = 120_000


def deliverable_text(run: Run, name: str) -> str:
    """A delivered document's text, by its name in `DELIVERABLES`. Raises a 404 for any other name or a file not there."""
    if name not in DELIVERABLE_NAMES:
        # On the name alone, before the disk is touched — as `serve_artifact` does, and for the
        # same reason: whether a file we would never serve exists is not a visitor's to learn.
        raise HTTPException(status_code=404, detail=f"not a deliverable: {name}")

    try:
        path = contain(run.project.root, name)
    except StudioError as exc:
        raise HTTPException(status_code=404, detail=str(exc)) from exc

    if not path.is_file():
        # Distinct from "not a deliverable" in wording only — both are 404, since the difference
        # is not something worth publishing. The listing is how the page avoids asking at all.
        raise HTTPException(status_code=404, detail=f"not written yet: {name}")

    return path.read_text(encoding="utf-8", errors="replace")


def contain(root: Path, name: str) -> Path:
    """Resolves `name` under `root`, refusing anything that escapes it.

    Written the way `ProjectPath.Resolve` is written on the .NET side: resolve first, then check the
    result is still inside. Testing the *string* for `..` is the version that looks right and is not
    — it misses an absolute path, a symlink, and every encoding of a separator the platform accepts.
    """
    root = Path(root).resolve()
    candidate = (root / name).resolve()

    if candidate != root and root not in candidate.parents:
        raise StudioError(f"that path is outside {root.name}: {name}")

    return candidate


def private(relative: str) -> bool:
    """Whether a project-relative path lies in one of the director's own folders."""
    first = relative.replace("\\", "/").lstrip("/").split("/", 1)[0].lower()
    return first in PRIVATE_FOLDERS


def recorded_render(run: Run, path: Path) -> bool:
    """Whether the project's server record has a `render` event naming exactly this file as a PDF.

    Compared on resolved paths, so the record's `artifacts/poster.pdf` matches a request for it however
    it was spelt. Any run in the project counts: the record outlives runs, and an earlier run's print file
    is still one the engine wrote.
    """
    root = Path(run.project.root).resolve()
    for event in read_events(run.project.server_events):
        if event.get("type") != "render" or (event.get("format") or "").lower() != "pdf":
            continue
        artifact = event.get("artifact")
        if not artifact:
            continue
        try:
            if contain(root, artifact) == path:
                return True
        except StudioError:
            continue
    return False


def artifact_file(run: Run, name: str) -> Path | None:
    """The file the artifact route serves for `name`, or None if it would refuse it.

    Containment says *inside the project* and the suffix allowlist says *and it is a render*. A refusal is
    decided on the name alone, before the disk is touched, wherever it can be: whether a file exists is not
    something a visitor should learn about a path we would never serve.
    """
    suffix = Path(name).suffix.lower()
    if suffix not in ARTIFACT_SUFFIXES or private(name):
        return None
    try:
        path = contain(run.project.root, name)
    except StudioError:
        return None
    # The same rule after resolution, so `artifacts/../documents/x.jpg` cannot walk round it.
    if private(path.relative_to(Path(run.project.root).resolve()).as_posix()):
        return None
    if suffix in RECORDED_ONLY_SUFFIXES and not recorded_render(run, path):
        return None
    return path if path.is_file() else None


def artifact_ref(run: Run, ref: str) -> str | None:
    """The project-relative path a document's mention of a render names, if the artifact route would serve it.

    Documents name renders as the project knows them (`artifacts/03_matrix_a.png`, `output.webp`) and, in a list
    after one such path, by file name alone (`03_kit.png`), so a bare name is also tried under `artifacts/`.
    """
    for candidate in (ref, f"artifacts/{ref}") if "/" not in ref else (ref,):
        if artifact_file(run, candidate) is not None:
            return candidate
    return None


#: Rasters before vector in the finished-piece row. The first entry is what the page shows when a
#: reader clicks, and a raster is the one that always displays; the SVG is the file they want *after*
#: seeing it. Not a claim about which is the real deliverable — for a vector piece that is the SVG.
#: A video comes first of all: it is the film with its sound, and a WebP beside it is a silent copy.
#: The print PDF comes last: it is the file sent to a print shop, and no browser shows it as a picture.
FORMAT_ORDER = ("mp4", "webm", "webp", "png", "jpeg", "jpg", "svg", "pdf")

#: The names the workflows give the finished piece (`output.mp4`, `output.svg`; `artifacts/final.svg` where a workflow
#: names none and the agent chose). A per-audience `final_a` is found by `final_renders` before this is asked.
PIECE_STEMS = ("output", "final")

#: Pieces a workflow delivers beside its finished piece, by the name its instructions give them, in reading order, as a
#: reader would call each and what it holds. **Per workflow**, because the names are not unique to one: a poster run
#: draws a `03_kit` too, and there it is working, not delivered. The logo workflow's mark is `final`, and an identity is
#: the mark with the boards that prove it: polson_graphics_studio_logo drew all of these and its page offered one.
SHEETS: dict[str, tuple[tuple[str, str, str], ...]] = {
    "logo": (
        ("brand_sheet", "Brand sheet", "the mark presented: its lockups, colours, clear space and type"),
        ("06_favicon_ladder", "Scale ladder", "the mark from full size down to a 16 px favicon"),
        ("06_monochrome_test", "Monochrome", "the mark in one colour: positive, knockout, greyscale and app icon"),
        ("03_kit", "Kit of parts", "the shapes the mark is built from, and what else they make"),
    ),
}

#: The piece as a workflow with sheets calls it, beside them: "the finished piece" says nothing next to a brand sheet.
PIECE_TITLES: dict[str, tuple[str, str]] = {"logo": ("The mark", "the mark itself, in each format the brief asked for")}

#: Workflows whose `Stage.mockup` renders are delivered after the sheets, one each. A mock-up is never the piece (it is
#: recorded as a sheet so that it cannot be), but a logo's mock-ups are the identity applied, which the client asked for.
MOCKUPS = {"logo"}

#: The books the workflows name (`Stage.book`), as a reader would call them and with what each holds. Any other PDF a
#: run sets beside the piece is listed under its file name.
BOOKS: dict[str, tuple[str, str]] = {
    "pitch": ("Pitch", "the chosen concept as the client reads it, finished: the treatment, the board and the work"),
    "process": ("Process book", "how the work was arrived at: the brief, the research, the concepts and the checks"),
}


def books(run: Run, piece: set[str]) -> list[dict[str, Any]]:
    """The PDFs this run set that are not part of the piece, in the order first written, each once."""
    events = read_events(run.project.server_events)
    executions = research_executions(events)
    found: dict[str, dict[str, Any]] = {}
    for event in events:
        artifact = event.get("artifact") or ""
        if (event.get("type") != "render" or (event.get("format") or "").lower() != "pdf" or not artifact
                or artifact in piece or artifact in found or is_research(event, executions)
                or (run.since and (event.get("ts") or "") < run.since)):
            continue
        if (path := artifact_file(run, artifact)) is None:
            continue
        title, what = BOOKS.get(path.stem.lower(), (path.stem.replace("_", " ").capitalize(), "a book the studio set"))
        found[artifact] = {"kind": "book", "name": path.name, "path": artifact, "title": title, "what": what,
                           "bytes": path.stat().st_size}
    return list(found.values())


def mockups(run: Run) -> list[dict[str, Any]]:
    """This run's `Stage.mockup` renders, one entry each in the order first written, the last write of each kept."""
    events = read_events(run.project.server_events)
    executions = research_executions(events)
    found: dict[str, dict[str, Any]] = {}
    for event in events:
        artifact = event.get("artifact") or ""
        if (event.get("type") != "render" or event.get("kind") != "mockup" or not artifact
                or is_research(event, executions) or (run.since and (event.get("ts") or "") < run.since)):
            continue
        if (path := artifact_file(run, artifact)) is None:
            continue
        place = path.stem.lower().removeprefix("mockup").strip("_- ").replace("_", " ") or event.get("setting") or ""
        # The vehicle in both: the Deliverables tab shows only `what`, and four identical captions say nothing.
        found[artifact] = {"kind": "render", "name": path.stem, "title": f"Mock-up: {place}" if place else "Mock-up",
                           "what": f"{place + ': ' if place else ''}a drawn mock-up of the mark in use, "
                                   "not a photograph of a real one",
                           "state": run_state(run),
                           "formats": [{"format": path.suffix.lower().lstrip("."), "path": artifact,
                                        "bytes": path.stat().st_size}]}
    return list(found.values())


#: A finished piece per audience, as the poster and trailer workflows name them when a brief names several:
#: `final_a`, `final_b`… The letter is the audience's, as in the brief.
AUDIENCE_FINAL = re.compile(r"final_([a-z])")


def final_renders(run: Run) -> list[dict[str, Any]]:
    """The finished pieces: one, or one per audience.

    **One per audience when the run delivered a final per audience** (`final_a`, `final_b`…), in letter order,
    and nothing else — a two-audience poster or trailer pair is two pieces, and with only the last shown the run
    page told a judge that a run made for two cities made one film. Otherwise the single piece `final_render`
    describes.
    """
    # Scoped to this run as `final_render` is: a previous run's finals in the same project must not hide this run's piece.
    events = read_events(run.project.server_events)
    executions = research_executions(events)
    letters = sorted({m.group(1) for e in events
                      if e.get("type") == "render" and not (run.since and (e.get("ts") or "") < run.since)
                      and not is_research(e, executions)
                      and (e.get("motion") or "").lower() not in ("sheet", "board")
                      and (m := AUDIENCE_FINAL.fullmatch(Path(e.get("artifact") or "").stem))})
    if not letters:
        return [piece] if (piece := final_render(run)) else []
    # **An `output` piece is the one audience left without a final, when exactly one is.** anthropic_s_1_cc named
    # films B and C `final_b`, `final_c` and film A `output.mp4`, and the page showed a three-city run as two films.
    # With two or more audiences missing, which of them it is would be a guess, so it is left out.
    asked = {a.get("letter", "").lower() for a in front.read_request(Path(run.project.root)).get("audiences") or []
             if isinstance(a, dict)} - {""}
    stray = next(iter(missing)) if len(missing := asked - set(letters)) == 1 else None
    if stray and final_render(run, only=lambda artifact: Path(artifact).stem == "output"):
        letters = sorted([*letters, stray])
    pieces = []
    for letter in letters:
        name = "output" if letter == stray else f"final_{letter}"
        piece = final_render(run, only=lambda artifact, n=name: Path(artifact).stem == n)
        if piece:
            piece["what"] = f"the finished piece for audience {letter.upper()}"
            piece["audience"] = letter.upper()
            pieces.append(piece)
    return pieces


def final_render(run: Run, only=None) -> dict[str, Any] | None:
    """The finished piece: the last render of each format under the piece's one name, as **one** entry. `only`,
    when given, keeps the renders whose artifact it accepts — one audience's final.

    **Read from the run record rather than from a filename, because the filename is not knowable.**
    Three of the eight workflows prescribe no name for the final image at all — `vector_infographic`
    among them — so the agent invents one, and a measured run of it delivered `artifacts/final.svg`
    where the convention elsewhere is `output.svg`. A closed list of names would therefore have
    missed the deliverable on exactly the workflow whose deliverable is the point, which is the same
    failure that would have dropped `findings.md` from `DELIVERABLES`.

    Every `render` event names its artifact and its format, so the last of each is the delivered
    picture wherever it was put and whatever it was called.

    **One entry, not one per format.** A raster and a vector of the same artwork are one deliverable
    in two forms; listing them as two rows invites a reader to think the run produced two pieces.

    **Motion changes "the last of each format" in two ways.** A contact sheet (`motion: sheet`) is the
    agent's view of an animation, never the piece, so it is skipped. And an animation is written
    *during* a script while an `outFile` still is written after it, so the still would win "latest
    webp" from the same execution: a moving render therefore beats a still of its format whenever
    it came, and only a later moving render replaces it.
    """
    events = read_events(run.project.server_events)
    executions = research_executions(events)
    candidates = []
    for event in events:
        if event.get("type") != "render" or is_research(event, executions):
            continue
        # Scoped to this run exactly as the curve is: the event files belong to the project and
        # outlive any one run, so without this an observation shows the previous run's picture.
        if run.since and (event.get("ts") or "") < run.since:
            continue
        # A board (comp.board) is a deliverable but not the piece: the film it storyboards is.
        if (event.get("motion") or "").lower() in ("sheet", "board"):
            continue
        fmt, artifact = (event.get("format") or "").lower(), event.get("artifact")
        if fmt and artifact and (only is None or only(artifact)):
            candidates.append(event)

    # **The piece is one name in several formats, never the last render of each.** nightshift5's last PNG was a probe
    # and its last PDF the pitch book, and the film was offered as `.mp4 .webp .png .pdf`. The name the workflows give
    # it wins where the run wrote one; otherwise the name of its latest moving render, else of its best format.
    stems = {Path(e["artifact"]).stem for e in candidates}
    stem = next((s for s in PIECE_STEMS if s in stems), None)
    if stem is None and candidates:
        moving = [e for e in candidates if (e.get("motion") or "").lower() in ("animation", "svg", "video")]
        best = moving[-1] if moving else min(reversed(candidates), key=lambda e: (
            FORMAT_ORDER.index(e["format"].lower()) if e["format"].lower() in FORMAT_ORDER else 99))
        stem = Path(best["artifact"]).stem

    latest: dict[str, tuple[bool, dict[str, Any]]] = {}
    for event in candidates:
        if Path(event["artifact"]).stem != stem:
            continue
        fmt = event["format"].lower()
        moving = (event.get("motion") or "").lower() in ("animation", "svg", "video")
        held = latest.get(fmt)
        if held is None or moving or not held[0]:
            latest[fmt] = (moving, event)       # later events win within the same kind

    formats = []
    for fmt in sorted(latest, key=lambda f: (FORMAT_ORDER.index(f) if f in FORMAT_ORDER else 99, f)):
        moving, event = latest[fmt]
        artifact = event["artifact"]
        if Path(artifact).suffix.lower() not in ARTIFACT_SUFFIXES:
            # The artifact route would refuse it, so offering it here would be a link to a 404.
            continue
        try:
            path = contain(run.project.root, artifact)
        except StudioError:
            continue
        if path.is_file():
            entry: dict[str, Any] = {"format": fmt, "path": artifact, "bytes": path.stat().st_size}
            if moving:
                entry["animated"] = True
                if isinstance(event.get("durationMs"), (int, float)):
                    entry["durationMs"] = event["durationMs"]
            formats.append(entry)

    if not formats:
        return None

    # Named by the stem when the formats share one — `final`, not `final.webp` beside an `svg`
    # button, which reads as though the row were the raster and the vector something else. They
    # usually do share it, because one script writes both with `outFile` and `outSvg`.
    stems = {Path(f["path"]).stem for f in formats}
    name = stems.pop() if len(stems) == 1 else Path(formats[0]["path"]).name

    return {"kind": "render", "name": name, "what": "the finished piece",
            "state": run_state(run), "formats": formats}


def run_state(run: Run) -> str:
    """How this run ended, from `run.end`: `completed`, `halted`, `failed`, or `unknown`.

    **`unknown` is mostly about live runs, not old ones.** A run still in progress has no `run.end`
    either, and this panel fills as the work proceeds — so reading a missing ending as "did not
    finish" would put *the run was halted* under the picture of a run that is at that moment still
    drawing. Absence is the normal mid-run state.

    It also covers runs recorded before `run.end` existed, which is every archived run older than
    2026-09-08. That case matters less; the live one is why the value is here.

    Only a recorded ending is ever asserted, and the page says nothing at all for `unknown`.
    """
    for event in reversed(read_events(run.project.agent_events)):
        if event.get("type") != "run.end":
            continue
        if run.since and (event.get("ts") or "") < run.since:
            continue
        return str(event.get("reason") or "unknown")
    return "unknown"


def has_record(project: Path) -> bool:
    """Whether anything has ever run in this project, judged by its own event record.

    **The one signal that works on both runtimes.** `conversationId` in `project.json` is written by
    the Antigravity orchestrator and by nothing else, so asking it on an ADK project always answers
    no — see the note in `discover`. A generated project has an events directory and no files in it;
    the first thing any run writes, on either path, is a line into one of them.

    Deliberately checks for a non-empty *file* rather than for the directory: the generator creates
    `events/` up front, so its presence says only that the project was made properly. A zero-byte
    file is treated as no record for the same reason — it is what an interrupted create leaves.
    """
    try:
        return any(path.stat().st_size > 0 for path in (project / "events").glob("*.jsonl"))
    except OSError:
        # A project directory that cannot be read is a worse problem than this answer, and
        # `discover` reports it separately from the row's own `why`.
        return False


def discover(root: Path) -> list[dict[str, str]]:
    """Every runnable project under `root`, shallowly.

    See `has_record` for why a project's state is read off the record rather than off `project.json`.

    A project is a directory with a `project.json`. Unreadable ones are listed with the reason rather
    than hidden, because a project that cannot be run is exactly what someone needs to see.
    """
    found_projects = []
    for manifest in sorted(Path(root).glob("*/project.json")):
        entry = {"name": manifest.parent.name, "path": manifest.parent.name, "why": ""}
        try:
            data = json.loads(manifest.read_text(encoding="utf-8-sig"))
            entry["workflow"] = data.get("workflow", "?")
            entry["profile"] = data.get("profile", "?")

            # A project that has run before will *continue* rather than start over, which changes
            # what a useful opening prompt is. The form has to say so before the turn is spent.
            #
            # **`conversationId` alone answered this for the wrong runtime.** It is written by
            # `orchestrator/project.py` and by nothing else — `ProjectGenerator` sets it to null for
            # an orchestratable project and omits it entirely otherwise — so on the ADK runtime it is
            # never populated and every project read "not started" for ever, including ones that had
            # run, drawn, and been killed by a container restart mid-flight. Three of them were
            # sitting on the deployed studio saying they had never begun while their artifacts and
            # all three event logs were in the bucket.
            #
            # The record answers it for both runtimes: a generated project has an **empty** events
            # directory, and the first thing any run writes is a line into one of those files.
            entry["session"] = bool(data.get("conversationId")) or has_record(manifest.parent)

            # Runnability is decided by the same things `project.load` decides it by, and not by the
            # `profile` label, which since every Antigravity project carries a tool policy records
            # only what the project was generated for. Two sources of truth for one question is how a
            # page comes to disagree with the runner.
            #
            # The host check was missing while `load` had it, so a project generated for Claude Code
            # offered an enabled Start button that failed on submit. That is now the ordinary kind of
            # project here rather than an oddity — it is the one Watch exists for — so the row says
            # what can be done with it instead of finding out after the click.
            if (data.get("sdk") or "agy").lower() != "agy":
                entry["why"] = (f"generated for '{data.get('sdk')}' — the orchestrator runs "
                                f"Antigravity projects only. Work it in that host and Watch it here")
            elif not (manifest.parent / "agent.config.json").is_file():
                entry["why"] = ("no agent.config.json — the orchestrator would have no tool policy "
                                "for it. Regenerate it, or open it with a desktop host")
        except Exception as exc:  # noqa: BLE001
            entry["workflow"] = entry["profile"] = "?"
            entry["session"] = False
            entry["why"] = f"unreadable project.json: {exc}"
        found_projects.append(entry)
    return found_projects


def found(registry: Registry, run_id: str) -> Run:
    if (run := registry.get(run_id)) is None:
        raise HTTPException(status_code=404, detail=f"no such run: {run_id}")
    return run


def refuse(request: Request, why: str, form: dict[str, str] | None = None) -> Any:
    """A refusal a visitor can act on, rendered as the page they were on rather than as a stack.

    `form` gives back what they typed. A refused brief that clears the textarea is a refusal that
    costs the visitor their work, which is a worse outcome than whatever was wrong with it.

    **It has to build the same context the index does, and it did not.** `observe_only` and
    `create_at` were missing, and Jinja renders an undefined name as falsy rather than complaining —
    so on the ADK runtime, where `observe_only` is True, any refusal re-rendered this page with the
    Start button and the prompt box that host cannot honour. A visitor's next click then failed for a
    second, unrelated reason. Add a key to the index and add it here.
    """
    return TEMPLATES.TemplateResponse(request, "index.html", {
        "base": base(request),
        "root": request.app.state.root,
        "projects": discover(request.app.state.root),
        "archived": archive.restorable(request.app.state.root),
        "runs": [r.summary() for r in request.app.state.registry.runs],
        "active": (a := request.app.state.registry.active) and a.id,
        "workflows": projects.WORKFLOWS,
        "all_types": projects.ALL_TYPES,
        "observe_only": request.app.state.observe_only,
        "create_at": request.app.state.create_at,
        "console_at": request.app.state.console_at,
        "refused": why,
        "form": form or {},
    }, status_code=409)
