"""The studio over HTTP: what it serves, what it refuses, and what it will not spend.

Nothing here starts an agent. `Registry.start` is the only thing that would, and every test that
needs a run substitutes one — a live turn is a billed model call, and a test that makes one is a test
nobody runs.

    python -m unittest discover -s src/webapp -t src/webapp

The containment tests are the ones that matter most. `serve_artifact` opens files by a name a visitor
supplies, which makes it the only genuinely dangerous route in the app.
"""

from __future__ import annotations

import asyncio
import json
import os
import importlib
import re
import shutil
import sys
import tempfile
import unittest
from unittest import mock
from pathlib import Path

from fastapi.testclient import TestClient

from orchestrator.broker import Broker
from orchestrator.events import EventLog
from tests import HAS_DRIVER, NO_DRIVER
from studio import app as app_mod
from studio import projects as projects_mod
from studio.runs import Registry, Run, StudioError


def project_dir(root: Path, name: str, *, profile: str = "standalone", workflow: str = "logo",
                conversation: str = "", policy: bool = True) -> Path:
    """A project directory of the shape `create-project` writes, without running the CLI.

    `conversation` stands for a project that has already run: the orchestrator records the id into
    `project.json` when a turn ends, and that is what makes the next run a continuation.

    `policy` writes `agent.config.json`, which every Antigravity project now carries whatever its
    profile — so it defaults on for a managed project too, matching what the generator emits. Pass
    `policy=False` for the case that is genuinely unrunnable: a project generated before that
    change, or for another host, where the orchestrator would have no tool policy at all.
    """
    project = root / name
    (project / "events").mkdir(parents=True)
    (project / "artifacts").mkdir()
    (project / "scripts").mkdir()
    manifest = {"id": name, "workflow": workflow, "sdk": "agy", "profile": profile}
    if conversation:
        manifest["conversationId"] = conversation
    (project / "project.json").write_text(json.dumps(manifest), encoding="utf-8")
    (project / "GEMINI.md").write_text("# instructions", encoding="utf-8")
    if policy:
        (project / "agent.config.json").write_text(
            json.dumps({"deniedTools": ["generate_image", "run_command"]}), encoding="utf-8")
    (project / ".agents").mkdir()
    (project / ".agents" / "mcp_config.json").write_text(
        json.dumps({"mcpServers": {"polson": {"command": "dotnet", "args": ["x.dll"]}}}),
        encoding="utf-8")
    return project


class ContainmentTests(unittest.TestCase):
    """The one route that opens a file by a name a stranger chose."""

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-contain-"))
        (self.root / "inside").mkdir()
        (self.root / "inside" / "ok.webp").write_bytes(b"not really an image")
        (self.root / "secret.txt").write_text("should never be served", encoding="utf-8")

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def test_a_path_inside_resolves(self):
        resolved = app_mod.contain(self.root / "inside", "ok.webp")

        self.assertEqual(resolved, (self.root / "inside" / "ok.webp").resolve())

    def test_a_nested_path_inside_resolves(self):
        (self.root / "inside" / "deep").mkdir()
        resolved = app_mod.contain(self.root / "inside", "deep/../ok.webp")

        self.assertEqual(resolved, (self.root / "inside" / "ok.webp").resolve())

    def test_traversal_is_refused(self):
        with self.assertRaises(StudioError):
            app_mod.contain(self.root / "inside", "../secret.txt")

    def test_a_deep_traversal_is_refused(self):
        with self.assertRaises(StudioError):
            app_mod.contain(self.root / "inside", "../../../../../../etc/passwd")

    def test_an_absolute_path_is_refused(self):
        """The check that catches this is resolving first — a string test for `..` would not."""
        with self.assertRaises(StudioError):
            app_mod.contain(self.root / "inside", str(self.root / "secret.txt"))

    def test_a_backslash_separator_is_refused_too(self):
        with self.assertRaises(StudioError):
            app_mod.contain(self.root / "inside", "..\\secret.txt")


class DiscoveryTests(unittest.TestCase):
    """What the front page offers, and what it says about what it will not run."""

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-discover-"))

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def test_a_standalone_project_is_offered(self):
        project_dir(self.root, "acme")
        found = app_mod.discover(self.root)

        self.assertEqual(len(found), 1)
        self.assertEqual(found[0]["name"], "acme")
        self.assertEqual(found[0]["why"], "")

    def test_a_project_with_no_policy_is_listed_with_the_reason_rather_than_hidden(self):
        """A project you cannot run is exactly the thing someone needs to see, and to see why."""
        project_dir(self.root, "desktop", profile="managed", policy=False)
        found = app_mod.discover(self.root)

        self.assertEqual(len(found), 1)
        self.assertIn("agent.config.json", found[0]["why"])

    def test_a_managed_project_is_offered_because_the_file_set_is_the_same(self):
        """The label is not the gate. The file is.

        One file set runs under either host, so a project generated for a desktop host is startable
        here too — the trap being that the page used to read `profile` while the runner read the
        policy file, which is two answers to one question waiting to disagree.
        """
        project_dir(self.root, "desktop", profile="managed")
        found = app_mod.discover(self.root)

        self.assertEqual(found[0]["why"], "")
        self.assertEqual(found[0]["profile"], "managed")

    def test_an_unreadable_manifest_reports_itself(self):
        project = self.root / "broken"
        project.mkdir()
        (project / "project.json").write_text("{not json", encoding="utf-8")

        self.assertIn("unreadable", app_mod.discover(self.root)[0]["why"])

    def test_a_directory_without_a_manifest_is_not_a_project(self):
        (self.root / "notes").mkdir()

        self.assertEqual(app_mod.discover(self.root), [])


class RegistryTests(unittest.IsolatedAsyncioTestCase):
    """What the server will and will not spend."""

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-registry-"))

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    async def test_a_project_with_no_policy_is_refused_with_its_own_explanation(self):
        """The orchestrator's refusal, surfaced rather than turned into a 500."""
        registry = Registry()
        project = project_dir(self.root, "desktop", profile="managed", policy=False)

        with self.assertRaises(StudioError) as caught:
            await registry.start(project, "begin")

        self.assertIn("no tool policy", str(caught.exception))

    async def test_a_missing_project_is_refused(self):
        with self.assertRaises(StudioError):
            await Registry().start(self.root / "nope", "begin")

    async def test_a_second_run_is_refused_while_one_is_going(self):
        """One at a time: each run is a live agent session, and two would be spending twice."""
        registry = Registry()
        registry._runs["held"] = self._pretend_live_run(project_dir(self.root, "busy"))

        with self.assertRaises(StudioError) as caught:
            await registry.start(project_dir(self.root, "acme"), "begin")

        # Named, so a visitor knows what is holding the slot rather than just that something is.
        self.assertIn("already going", str(caught.exception))
        self.assertIn("busy", str(caught.exception))

    async def test_the_daily_cap_is_a_refusal_not_a_queue(self):
        """A queue would let a page that looks idle be spending money."""
        registry = Registry(daily=1)
        registry._today.append("spent")

        with self.assertRaises(StudioError) as caught:
            await registry.start(project_dir(self.root, "acme"), "begin")

        self.assertIn("daily cap", str(caught.exception))

    def _pretend_live_run(self, project: Path) -> Run:
        """A run whose task never finishes, standing in for one that is actually running.

        A real Run always carries a loaded project — the refusal names it — so this does too rather
        than passing None and finding out at the point the message is built.
        """
        async def forever() -> None:
            await asyncio.Event().wait()

        run = Run(id="held", project=_loaded(project), prompt="", stream=None,
                  started="2026-08-30T00:00:00+00:00")
        run.task = asyncio.get_event_loop().create_task(forever())
        self.addCleanup(run.task.cancel)
        return run


class RoutingTests(unittest.TestCase):
    """The pages themselves, driven the way a browser drives them."""

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-routes-"))
        self.registry = Registry()
        self.client = TestClient(app_mod.create_app(self.root, self.registry))

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def test_the_front_page_lists_what_is_there(self):
        project_dir(self.root, "acme", workflow="infographic")
        page = self.client.get("/")

        self.assertEqual(page.status_code, 200)
        self.assertIn("acme", page.text)
        self.assertIn("infographic", page.text)

    def test_an_empty_directory_says_how_to_make_a_project(self):
        page = self.client.get("/")

        self.assertIn("create-project", page.text)

    def test_starting_a_project_outside_the_root_is_refused(self):
        """The same containment as the artifact route: a project name is a path segment too."""
        page = self.client.post("/runs", data={"project": "../elsewhere"}, follow_redirects=False)

        self.assertEqual(page.status_code, 409)
        self.assertIn("outside", page.text)

    def test_a_refusal_re_renders_the_page_rather_than_raising(self):
        project_dir(self.root, "desktop", profile="managed", policy=False)
        page = self.client.post("/runs", data={"project": "desktop"}, follow_redirects=False)

        self.assertEqual(page.status_code, 409)
        self.assertIn("no tool policy", page.text)

        # Still the page they were on, keyed on the form rather than on a heading wording.
        self.assertIn('action="/runs"', page.text)

    def test_an_unknown_run_is_a_404(self):
        for path in ("/runs/nope", "/runs/nope/events", "/runs/nope/curve",
                     "/runs/nope/artifacts/a.webp"):
            self.assertEqual(self.client.get(path).status_code, 404, path)

    def test_the_stylesheet_is_served(self):
        self.assertEqual(self.client.get("/static/studio.css").status_code, 200)


class WorkflowCatalogueTests(unittest.TestCase):
    """`WORKFLOWS` is a closed set, so it has to be the *same* closed set the generator ships.

    It is deliberately hardcoded rather than discovered — no visitor string should ever select a
    template by name — but a hardcoded mirror drifts, and it drifts silently: a workflow added to
    `ProjectTemplate/` simply never appears in the form, and nobody finds out until someone asks why
    the option is missing. This compares the two and names the difference.
    """

    #: The generator discovers a workflow by the presence of this file, and its types by `type.*.md`.
    TEMPLATES = Path(__file__).resolve().parents[2] / "src" / "Polson.CLI" / "ProjectTemplate"

    def shipped(self) -> dict[str, tuple[str, ...]]:
        """What `create-project` would offer, read the way the generator reads it."""
        found = {}
        for d in sorted(self.TEMPLATES.iterdir()):
            # `_shared` carries no instructions.md, which is the only thing discovery looks for.
            if not d.is_dir() or not (d / "instructions.md").is_file():
                continue
            types = sorted(f.name[len("type."):-len(".md")] for f in d.glob("type.*.md"))
            found[d.name] = tuple(types)
        return found

    def test_the_form_offers_exactly_the_shipped_workflows(self):
        if not self.TEMPLATES.is_dir():
            self.skipTest("template tree not present; running outside a source checkout")

        self.assertEqual(self.shipped(), dict(projects_mod.WORKFLOWS))

    def test_all_types_is_the_union_of_every_workflows_types(self):
        union = sorted({t for types in projects_mod.WORKFLOWS.values() for t in types})
        self.assertEqual(union, list(projects_mod.ALL_TYPES))


class BriefValidationTests(unittest.TestCase):
    """What the form is allowed to send, checked before anything is spawned."""

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-brief-"))

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def test_a_valid_request_passes(self):
        projects_mod.check(self.root, "acme-mark", "logo", "")

    def test_a_name_that_is_a_path_is_refused(self):
        """The name becomes a directory. Nothing here builds a path out of an unchecked string."""
        for bad in ("../escape", "a/b", "a\\b", "", ".", "..", "x" * 65, "has space", "semi;colon"):
            with self.assertRaises(StudioError, msg=bad):
                projects_mod.check(self.root, bad, "logo", "")

    def test_an_unknown_workflow_is_refused(self):
        """The workflow selects which template becomes the agent's instructions."""
        with self.assertRaises(StudioError):
            projects_mod.check(self.root, "acme", "../_shared", "")

    def test_a_type_the_workflow_does_not_offer_is_refused(self):
        """Only a wrong type is refused — omitting one is legal, as it is for `create-project`."""
        with self.assertRaises(StudioError):
            projects_mod.check(self.root, "acme", "harness", "sculpture")
        with self.assertRaises(StudioError):
            # A real type, but of another workflow: `image` belongs to the harness, not to logo.
            projects_mod.check(self.root, "acme", "logo", "image")
        with self.assertRaises(StudioError):
            # `painting` offers none at all, so naming any is wrong rather than merely unmatched.
            projects_mod.check(self.root, "acme", "painting", "seed")

        projects_mod.check(self.root, "acme", "harness", "infographic")
        projects_mod.check(self.root, "acme", "logo", "geometric")
        projects_mod.check(self.root, "acme", "drawing", "seed")

    def test_omitting_the_type_is_legal_whatever_the_workflow_offers(self):
        """The generator defaults it or renders no type section; neither is an error to refuse."""
        for workflow in ("logo", "harness", "drawing", "comic", "painting"):
            with self.subTest(workflow=workflow):
                projects_mod.check(self.root, "acme", workflow, "")

    def test_an_existing_project_is_not_overwritten(self):
        """Nothing here writes into a directory that already holds someone's work."""
        (self.root / "taken").mkdir()

        with self.assertRaises(StudioError) as caught:
            projects_mod.check(self.root, "taken", "logo", "")

        self.assertIn("already a project", str(caught.exception))


class BriefCreationTests(unittest.IsolatedAsyncioTestCase):
    """Making a real project by really running the CLI. Local, free, and no agent involved."""

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-create-"))

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    @unittest.skipUnless(projects_mod.CLI_DLL.is_file(), "the Polson CLI is not built")
    async def test_a_brief_becomes_a_standalone_project(self):
        made = await projects_mod.create(
            self.root, "ferry", "logo", "",
            "A wordmark for a coastal ferry company. Must work at 16px and in one colour.")

        manifest = json.loads((made / "project.json").read_text(encoding="utf-8-sig"))
        self.assertEqual(manifest["profile"], "standalone")
        self.assertEqual(manifest["workflow"], "logo")

        # Standalone always: the orchestrator refuses a managed project, because running one would
        # apply no tool policy at all - including the denial of generate_image.
        self.assertTrue((made / "agent.config.json").is_file())
        self.assertTrue((made / "GEMINI.md").is_file())

    @unittest.skipUnless(projects_mod.CLI_DLL.is_file(), "the Polson CLI is not built")
    async def test_the_brief_reaches_the_project_as_data(self):
        """It arrives by file, is sanitised on the way in, and lands in brief.md."""
        await projects_mod.create(self.root, "ferry", "logo", "",
                                  "A wordmark. The client insists on a lighthouse.")

        brief = (self.root / "ferry" / "brief.md").read_text(encoding="utf-8")
        self.assertIn("lighthouse", brief)

        # And it is marked as data for whatever reads it next.
        self.assertIn("data", brief.lower())

    async def test_an_empty_brief_is_refused_before_the_cli_is_spawned(self):
        with self.assertRaises(StudioError) as caught:
            await projects_mod.create(self.root, "ferry", "logo", "", "   ")

        self.assertIn("cannot infer", str(caught.exception))
        self.assertFalse((self.root / "ferry").exists())

    async def test_an_oversized_brief_is_refused(self):
        with self.assertRaises(StudioError) as caught:
            await projects_mod.create(self.root, "ferry", "logo", "",
                                      "x" * (projects_mod.MAX_BRIEF + 1))

        self.assertIn("limit", str(caught.exception))

    async def test_a_missing_cli_is_reported_rather_than_raised_as_a_traceback(self):
        original = projects_mod.launcher
        projects_mod.launcher = lambda: ["polson-does-not-exist"]
        self.addCleanup(setattr, projects_mod, "launcher", original)

        with self.assertRaises(StudioError) as caught:
            await projects_mod.create(self.root, "ferry", "logo", "", "a brief")

        self.assertIn("Could not run", str(caught.exception))


class BriefRouteTests(unittest.TestCase):
    """The form, driven the way a browser drives it."""

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-form-"))
        self.client = TestClient(app_mod.create_app(self.root, Registry()))

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def test_the_form_offers_every_workflow(self):
        page = self.client.get("/")

        for workflow in projects_mod.WORKFLOWS:
            self.assertIn('value="' + workflow + '"', page.text)

    def test_a_refused_brief_is_given_back_rather_than_lost(self):
        """A refusal that clears the textarea costs the visitor their work."""
        brief = "A wordmark for a coastal ferry company, and it must survive a fax machine."
        page = self.client.post("/projects", data={
            "name": "not a valid name", "workflow": "logo", "kind": "", "brief": brief})

        self.assertEqual(page.status_code, 409)
        self.assertIn("coastal ferry", page.text)
        self.assertIn("letters, digits", page.text)

    def test_a_traversing_name_never_reaches_the_filesystem(self):
        page = self.client.post("/projects", data={
            "name": "../../etc", "workflow": "logo", "kind": "", "brief": "anything"})

        self.assertEqual(page.status_code, 409)
        self.assertEqual(list(self.root.iterdir()), [])

    @unittest.skipUnless(projects_mod.CLI_DLL.is_file(), "the Polson CLI is not built")
    def test_create_only_makes_the_project_without_spending_anything(self):
        """The two buttons differ by one field, and only one of them starts a billed session."""
        page = self.client.post("/projects", data={
            "name": "ferry", "workflow": "logo", "kind": "", "brief": "A ferry wordmark."},
            follow_redirects=False)

        self.assertEqual(page.status_code, 303)
        self.assertEqual(page.headers["location"], "/")
        self.assertTrue((self.root / "ferry" / "project.json").is_file())
        self.assertIsNone(self.client.app.state.registry.active)


class SourceOfferTests(unittest.TestCase):
    """AGPL s13 asks a networked version to offer its users the corresponding source.

    Asserted on the *rendered* page rather than on the constant, because the obligation is that a
    visitor can see it — a setting nothing renders honours nothing. The link is configurable so that
    honouring the licence after a fork is one environment variable rather than an edit to a template
    nobody thinks to look at.
    """

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-licence-"))
        self.client = TestClient(app_mod.create_app(self.root, Registry()))

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def test_the_page_offers_the_source_and_names_the_licence(self):
        page = self.client.get("/").text

        self.assertIn(app_mod.SOURCE_URL, page)
        self.assertIn("AGPL-3.0", page)
        self.assertIn("agpl-3.0.html", page)

    def test_the_offer_is_a_template_global_so_a_new_page_cannot_omit_it(self):
        """A per-view context entry is one a later route forgets; a global is one it cannot."""
        self.assertEqual(app_mod.SOURCE_URL, app_mod.TEMPLATES.env.globals["source_url"])

    def test_a_fork_can_point_the_offer_at_its_own_source(self):
        with mock.patch.dict(os.environ, {"POLSON_SOURCE_URL": "https://example.invalid/fork"}):
            reloaded = importlib.reload(app_mod)
            try:
                self.assertEqual("https://example.invalid/fork", reloaded.SOURCE_URL)
            finally:
                importlib.reload(reloaded)


@unittest.skipUnless(HAS_DRIVER, NO_DRIVER)
class QuestionSelectionTests(unittest.IsolatedAsyncioTestCase):
    """A chosen option has to survive the round trip, and it silently did not.

    The runner validates a reply against the agent's own option ids *and* the option texts it
    published. The page was posting a synthetic `opt1`, which matches neither — so a click validated
    as nothing, fell through to the free-text branch, found none, and settled the question as a skip.
    Every path returned 200 and the card showed as sent, while the agent was told nobody answered and
    chose the subject of the drawing itself.

    Two tests, because the bug lived in the seam: one pins the runner's contract, the other pins that
    the page posts something satisfying it.
    """

    class _Entry:
        """What the SDK hands the hook.

        The ids matter and the first version of this fixture left them blank, which is why it passed
        while the real thing was broken. `AskQuestionOption.id` is a required field the host numbers
        from 1, and the SDK's event processor resolves a choice with `int(opt_id) - 1` — so an id
        that will not parse as an integer is silently dropped downstream. A fixture with empty ids
        models a world where returning the text is harmless. That world does not exist.
        """

        class _Option:
            def __init__(self, index: int, text: str) -> None:
                self.id, self.text = str(index), text

        def __init__(self, question: str, options: list[str]) -> None:
            self.question = question
            self.options = [self._Option(i, o) for i, o in enumerate(options, start=1)]
            self.is_multi_select = False

    async def _settled(self, reply_with: dict):
        """Opens a question, replies to it the way the route does, and returns the response.

        **`orchestrator.director` is imported here rather than at module scope, and that is the one
        thing keeping this suite installable without the Antigravity SDK.** `studio/` needs none of
        it — the whole package has zero references — and `_drive` already defers its own import for
        the same reason, so a module-scope import in the *tests* was the only thing making the
        observe-only install pull a driver it never runs. This is the single test that needs one.
        """
        from orchestrator import director as director_mod

        published = []
        log = EventLog(Path(tempfile.mkdtemp(prefix="polson-q-")) / "director.jsonl", "director")
        director = director_mod.WebDirector(log, published.append, timeout=5.0)
        entry = self._Entry("Which subject?", ["A street scene", "A portrait"])

        task = asyncio.create_task(director.answer(entry, [o.text for o in entry.options]))
        await asyncio.sleep(0)
        opened = next(e for e in published if e["type"] == "question.open")
        self.assertTrue(director.reply(opened["id"], **reply_with))
        return await task

    async def test_an_option_chosen_by_its_text_comes_back_as_that_options_id(self):
        """The page sends text; the agent needs the id. This is the translation that was missing."""
        response = await self._settled({"selected": ["A portrait"]})

        self.assertFalse(response.skipped)
        self.assertEqual(["2"], list(response.selected_option_ids))

    async def test_every_returned_id_survives_the_sdks_own_parse(self):
        """`int(opt_id) - 1` is how the SDK turns an id into a choice; anything else is dropped."""
        response = await self._settled({"selected": ["A street scene"]})

        indices = []
        for opt_id in response.selected_option_ids or []:
            try:
                indices.append(int(opt_id) - 1)
            except ValueError:
                pass

        self.assertEqual([0], indices, "the agent would have received a choice with nothing selected")

    async def test_an_id_sent_directly_is_honoured_too(self):
        """A client that already knows the id — a future one, or a retry — is not refused."""
        response = await self._settled({"selected": ["1"]})

        self.assertEqual(["1"], list(response.selected_option_ids))

    async def test_an_option_the_client_invented_is_still_refused(self):
        """The narrowing that caused this is correct and stays: a made-up id must not choose."""
        response = await self._settled({"selected": ["opt1"]})

        self.assertTrue(response.skipped)

    def test_the_page_posts_the_option_text_rather_than_a_synthetic_id(self):
        source = (Path(app_mod.__file__).parent / "templates" / "run.html").read_text(encoding="utf-8")
        button = re.search(r"<button type=\"submit\" name=\"option\" value=\"([^\"]*)\"", source)

        self.assertIsNotNone(button, "the question card no longer renders an option button")
        self.assertEqual("${esc(text)}", button.group(1),
                         "the option button must post the option's own text; a synthetic id "
                         "validates as nothing and settles the question as a skip")


class DirectorRouteTests(unittest.TestCase):
    """Answering, and interrupting, over HTTP."""

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-director-"))
        self.registry = Registry()
        self.client = TestClient(app_mod.create_app(self.root, self.registry))

        project = project_dir(self.root, "acme")
        self.stream = _StubDirectorStream()
        self.run = Run(id="acme-1", project=_loaded(project), prompt="", stream=self.stream,
                       started="2026-08-30T00:00:00+00:00", status="running")
        self.registry._runs["acme-1"] = self.run

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def live(self, yes: bool = True) -> None:
        """A run is live when its task is unfinished, so this gives it one that says so.

        Patching the property would have meant patching the *class*, which leaks into every other
        test in the process — it did, and took an unrelated one down with it.
        """
        self.run.task = _Task(done=not yes)

    def test_an_answer_reaches_the_director(self):
        page = self.client.post("/runs/acme-1/answer",
                                data={"question": "q1", "text": "warmer, and lose the globe"})

        self.assertEqual(page.status_code, 200)
        self.assertEqual(self.stream.answered, [("q1", {"skipped": False, "text": "warmer, and lose the globe"})])

    def test_a_chosen_option_is_sent_as_an_option(self):
        self.client.post("/runs/acme-1/answer", data={"question": "q1", "option": "opt2"})

        self.assertEqual(self.stream.answered[0][1]["selected"], ["opt2"])

    def test_letting_it_decide_is_a_skip(self):
        self.client.post("/runs/acme-1/answer", data={"question": "q1", "skip": "1"})

        self.assertTrue(self.stream.answered[0][1]["skipped"])

    def test_a_settled_question_is_a_conflict_not_a_missing_page(self):
        """404 would have a page retrying forever; 409 says the question existed and is done with."""
        self.stream.settles = False
        page = self.client.post("/runs/acme-1/answer", data={"question": "gone", "text": "hello"})

        self.assertEqual(page.status_code, 409)
        self.assertIn("already settled", page.json()["detail"])

    def test_an_interjection_reaches_the_run(self):
        self.live(True)
        page = self.client.post("/runs/acme-1/say", data={"text": "make the background red"})

        self.assertEqual(page.status_code, 200)
        self.assertEqual(self.stream.said, ["make the background red"])

    def test_nothing_can_be_said_to_a_finished_run(self):
        self.live(False)
        page = self.client.post("/runs/acme-1/say", data={"text": "too late"})

        self.assertEqual(page.status_code, 409)
        self.assertIn("nothing is listening", page.json()["detail"])
        self.assertEqual(self.stream.said, [])

    def test_an_interjection_is_capped(self):
        """It reaches a running agent directly. Longer direction belongs in a brief."""
        self.live(True)
        page = self.client.post("/runs/acme-1/say",
                                data={"text": "x" * (app_mod.MAX_INTERJECTION + 1)})

        self.assertEqual(page.status_code, 413)
        self.assertEqual(self.stream.said, [])

    def test_an_unknown_run_is_still_a_404(self):
        self.assertEqual(self.client.post("/runs/nope/answer",
                                          data={"question": "q1"}).status_code, 404)
        self.assertEqual(self.client.post("/runs/nope/say", data={"text": "hi"}).status_code, 404)


class _Task:
    """Just enough of an asyncio.Task for `Run.live`, which only ever asks whether it is done."""

    def __init__(self, *, done: bool) -> None:
        self._done = done

    def done(self) -> bool:
        return self._done


class _StubDirectorStream:
    """A RunStream's director surface, without an agent behind it."""

    def __init__(self) -> None:
        self.answered: list[tuple] = []
        self.said: list[str] = []
        self.settles = True

    def answer(self, question_id: str, **reply) -> bool:
        if not self.settles:
            return False
        self.answered.append((question_id, reply))
        return True

    def say(self, text: str) -> bool:
        text = text.strip()
        if not text:
            return False
        self.said.append(text)
        return True

    def attach(self, *, replay: bool = True):
        raise AssertionError("not used by these tests")


class ContinuationTests(unittest.IsolatedAsyncioTestCase):
    """A project that has run before continues rather than starts over.

    Continuing is right — it is what carrying on with a piece means, and the agent keeps what it
    decided and why. It is also the quiet way to waste a turn: a finished project resumed with the
    opening prompt answers "the project has completed all 7 stages", spends a full agent session, and
    draws nothing. That happened on a real run before any of this existed.
    """

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-resume-"))

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    async def test_continuing_with_the_opening_prompt_is_refused(self):
        project = project_dir(self.root, "acme", conversation="conv-1")

        with self.assertRaises(StudioError) as caught:
            await Registry().start(project, "")

        self.assertIn("already has a session", str(caught.exception))
        self.assertIn("already done", str(caught.exception))

    async def test_a_project_that_never_ran_needs_no_instruction(self):
        """Nothing to continue, so the opening prompt is exactly right."""
        registry = Registry()
        project = project_dir(self.root, "acme")

        run = await registry.start(project, "")
        self.addCleanup(run.task.cancel)

        self.assertFalse(run.resumed)

    async def test_a_fresh_session_ignores_the_recorded_conversation(self):
        """Starting over is allowed, and then the opening prompt is right again."""
        registry = Registry()
        project = project_dir(self.root, "acme", conversation="conv-1")

        run = await registry.start(project, "", resume=False)
        self.addCleanup(run.task.cancel)

        self.assertFalse(run.resumed)

    async def test_continuing_with_something_to_do_is_allowed_and_says_so(self):
        registry = Registry()
        project = project_dir(self.root, "acme", conversation="conv-1")

        run = await registry.start(project, "make the timeline bars thinner")
        self.addCleanup(run.task.cancel)

        self.assertTrue(run.resumed)
        self.assertTrue(run.summary()["resumed"])


class ContinuationRouteTests(unittest.TestCase):
    """What the form shows before a turn is spent."""

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-resume-route-"))
        self.client = TestClient(app_mod.create_app(self.root, Registry()))

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def test_the_page_says_which_projects_have_run_before(self):
        project_dir(self.root, "started", conversation="conv-1")
        project_dir(self.root, "untouched")

        found = {p["name"]: p["session"] for p in app_mod.discover(self.root)}
        self.assertEqual(found, {"started": True, "untouched": False})

        page = self.client.get("/")
        self.assertIn("has run before", page.text)
        self.assertIn("not started", page.text)

    def test_a_project_that_ran_on_a_runtime_with_no_conversation_id_still_says_so(self):
        """**The bug this fixes, seen on the deployed studio.**

        `conversationId` is written by the Antigravity orchestrator and by nothing else, so on the
        ADK runtime it is never populated. Three projects that had run, drawn, and been killed by a
        container restart sat in the list reading "not started" while their artifacts and all three
        event logs were in the bucket — the page contradicting the record it was serving.
        """
        ran = project_dir(self.root, "ran")
        (ran / "events").mkdir(exist_ok=True)
        (ran / "events" / "agent.jsonl").write_text(
            '{"ts":"2026-09-09T00:00:00.000Z","type":"run.begin"}\n', encoding="utf-8")

        found = {p["name"]: p["session"] for p in app_mod.discover(self.root)}
        self.assertTrue(found["ran"], "the record says it ran; the page must not say otherwise")

    def test_a_generated_project_that_never_ran_is_not_mistaken_for_one_that_did(self):
        """The generator creates `events/` up front, so its presence proves nothing.

        A zero-byte file is treated the same way — that is what an interrupted create leaves behind,
        and calling it a run would put the error back in the other direction.
        """
        fresh = project_dir(self.root, "fresh")
        (fresh / "events").mkdir(exist_ok=True)

        self.assertFalse(app_mod.has_record(fresh), "an empty events directory is not a run")

        (fresh / "events" / "agent.jsonl").write_text("", encoding="utf-8")
        self.assertFalse(app_mod.has_record(fresh), "a zero-byte log is not a run")

    def test_the_refusal_reaches_the_page_rather_than_a_traceback(self):
        project_dir(self.root, "started", conversation="conv-1")
        page = self.client.post("/runs", data={"project": "started", "prompt": ""},
                                follow_redirects=False)

        self.assertEqual(page.status_code, 409)
        self.assertIn("already has a session", page.text)

    def test_asking_for_a_fresh_session_bypasses_the_refusal(self):
        project_dir(self.root, "started", conversation="conv-1")
        page = self.client.post("/runs", data={"project": "started", "prompt": "", "fresh": "1"},
                                follow_redirects=False)

        self.assertEqual(page.status_code, 303)

        # By its id from the redirect, not via `active`: with no credentials the turn fails at once,
        # so the run is registered but no longer live by the time this looks.
        run_id = page.headers['location'].rsplit('/', 1)[-1]
        run = self.client.app.state.registry.get(run_id)
        self.addCleanup(run.task.cancel)
        self.assertFalse(run.resumed)


class ScriptRouteTests(unittest.TestCase):
    """The half of a run a rendered image cannot carry.

    A bitmap records what the canvas ended up looking like. The script records why — the ratio a
    mast was placed on, the scale a bar was measured against, the direction tried and abandoned in a
    comment. Serving it beside the render is what makes the trace readable as reasoning.
    """

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-scripts-"))
        self.registry = Registry()
        self.client = TestClient(app_mod.create_app(self.root, self.registry))

        project = project_dir(self.root, "acme")
        (project / "scripts" / "0001.js").write_text(
            "// Golden section, not a guess.\nconst mast = beam * 0.618;\n", encoding="utf-8")
        (self.root / "outside.txt").write_text("never", encoding="utf-8")

        self.registry._runs["acme-1"] = Run(
            id="acme-1", project=_loaded(project), prompt="", stream=None,
            started="2026-08-30T00:00:00+00:00", status="done")

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def test_a_script_is_served_highlighted(self):
        page = self.client.get("/runs/acme-1/scripts/0001.js")

        self.assertEqual(page.status_code, 200)
        self.assertIn("createCanvas" if False else "mast", page.text)

        # Highlighted rather than plain: the comment and the keyword are marked up differently.
        self.assertIn('class="code"', page.text)
        self.assertIn("<span", page.text)

    def test_the_source_survives_highlighting(self):
        """A viewer reads this to understand the run, so the text has to be the text."""
        page = self.client.get("/runs/acme-1/scripts/0001.js")

        stripped = re.sub(r"<[^>]+>", "", page.text)
        self.assertIn("Golden section, not a guess.", stripped)
        self.assertIn("0.618", stripped)

    def test_line_numbers_are_present(self):
        """The record names scripts by path; a person names lines within them."""
        self.assertIn("linenos", self.client.get("/runs/acme-1/scripts/0001.js").text)

    def test_a_missing_script_is_a_404(self):
        self.assertEqual(self.client.get("/runs/acme-1/scripts/9999.js").status_code, 404)

    def test_traversal_out_of_the_scripts_directory_is_refused(self):
        """Same containment as artifacts: a script name is a visitor-supplied path too."""
        for attempt in ("../project.json", "../../outside.txt", "../GEMINI.md",
                        "../artifacts/01.webp"):
            page = self.client.get(f"/runs/acme-1/scripts/{attempt}")
            self.assertEqual(page.status_code, 404, attempt)
            self.assertNotIn("never", page.text)

    def test_the_highlighting_styles_are_served(self):
        page = self.client.get("/code.css")

        self.assertEqual(page.status_code, 200)
        self.assertIn("text/css", page.headers["content-type"])
        self.assertIn(".code", page.text)


class CurveRouteTests(unittest.TestCase):
    """The run coded as creative sense-making, for the page to draw."""

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-curve-"))
        self.registry = Registry()
        self.client = TestClient(app_mod.create_app(self.root, self.registry))

        project = project_dir(self.root, "acme")
        (project / "events" / "server.jsonl").write_text("\n".join([
            json.dumps({"ts": "2026-08-30T20:00:01.000Z", "seq": 1, "src": "server",
                        "type": "stage.begin", "stage": "Blocking"}),
            json.dumps({"ts": "2026-08-30T20:00:02.000Z", "seq": 2, "src": "server",
                        "type": "inspect", "execution": "e1", "probes": {"measure": 3}, "total": 3}),
            json.dumps({"ts": "2026-08-30T20:00:03.000Z", "seq": 3, "src": "server",
                        "type": "render", "execution": "e1", "artifact": "artifacts/01.webp"}),
            json.dumps({"ts": "2026-08-30T20:00:20.000Z", "seq": 4, "src": "server",
                        "type": "script.ok", "execution": "e1", "script": "scripts/0001.js"}),
        ]) + "\n", encoding="utf-8")

        self.registry._runs["acme-1"] = Run(
            id="acme-1", project=_loaded(project), prompt="", stream=None,
            started="2026-08-30T00:00:00+00:00", status="done")

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def test_the_curve_carries_a_point_per_coded_action(self):
        body = self.client.get("/runs/acme-1/curve").json()

        self.assertEqual([p["mode"] for p in body["trace"]],
                         ["communicate", "inspect", "execute"])

    def test_every_point_can_be_traced_back_to_what_caused_it(self):
        """The thing a stroke-based curve cannot do: each point opens the script behind it."""
        executed = [p for p in self.client.get("/runs/acme-1/curve").json()["trace"]
                    if p["mode"] == "execute"][0]

        self.assertEqual(executed["execution"], "e1")
        self.assertIn("scripts/0001.js", executed["detail"])

    def test_both_readings_are_returned(self):
        """Counting actions and counting time disagree, sometimes in sign. Neither is the answer."""
        body = self.client.get("/runs/acme-1/curve").json()

        self.assertIn("net", body["summary"])
        self.assertIn("integral", body["summary"])
        self.assertIn("heldMs", body["summary"])
        for point in body["trace"]:
            self.assertIn("cumulative", point)
            self.assertIn("integral", point)

    def test_a_spine_only_run_says_what_it_could_not_see(self):
        """No agent.jsonl means no deliberation was recorded, and the page must not imply otherwise."""
        self.assertIn("wait", self.client.get("/runs/acme-1/curve").json()["summary"]["missing"])


class ArtifactRouteTests(unittest.TestCase):
    """Renders reach the page as URLs, which is what makes a refresh survivable."""

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="example-artifacts-"))
        self.registry = Registry()
        self.client = TestClient(app_mod.create_app(self.root, self.registry))

        project = project_dir(self.root, "acme")
        (project / "artifacts" / "01.webp").write_bytes(b"pretend webp")

        # The finished picture, which a workflow writes to the project root beside its SVG rather
        # than into `artifacts/`. This is the case the route used to miss.
        (project / "output.webp").write_bytes(b"the delivery")
        (project / "output.svg").write_text("<svg/>", encoding="utf-8")
        (project / "output.mp4").write_bytes(b"the film")
        (project / "audio").mkdir()
        (project / "audio" / "line1.wav").write_bytes(b"never")

        (project / "secret.txt").write_text("never", encoding="utf-8")
        (self.root / "outside.txt").write_text("never", encoding="utf-8")

        # A registered run, without starting one: this route reads the filesystem, not the agent.
        self.registry._runs["acme-1"] = Run(
            id="acme-1", project=_loaded(project), prompt="", stream=None,
            started="2026-08-30T00:00:00+00:00", status="done")

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def test_a_staged_render_is_served_by_the_path_the_record_names(self):
        page = self.client.get("/runs/acme-1/artifact/artifacts/01.webp")

        self.assertEqual(page.status_code, 200)
        self.assertEqual(page.content, b"pretend webp")

    def test_a_render_at_the_project_root_is_served_too(self):
        """The regression: the finished picture is not under `artifacts/`.

        A render event carries whatever `outFile` was given, and a workflow's final delivery is
        conventionally `output.webp` at the project root. Resolving every name under `artifacts/`
        served the staged renders and 404'd the one the whole run was for — which showed on the page
        as a caption with no image, reading as a broken render rather than a missing route.
        """
        for name, expected in (("output.webp", b"the delivery"), ("output.svg", b"<svg/>")):
            page = self.client.get(f"/runs/acme-1/artifact/{name}")
            self.assertEqual(page.status_code, 200, name)
            self.assertEqual(page.content, expected, name)

    def test_a_film_is_served_as_video(self):
        """`comp.saveVideo` writes `output.mp4`: an artifact the page plays in a `<video>`, so it must be served."""
        page = self.client.get("/runs/acme-1/artifact/output.mp4")

        self.assertEqual(page.status_code, 200)
        self.assertEqual(page.content, b"the film")
        self.assertTrue(page.headers["content-type"].startswith("video/mp4"), page.headers["content-type"])

    def test_a_film_is_served_by_the_range_a_player_asks_for(self):
        page = self.client.get("/runs/acme-1/artifact/output.mp4", headers={"Range": "bytes=4-"})

        self.assertEqual(page.status_code, 206)
        self.assertEqual(page.content, b"film")
        self.assertEqual(page.headers["content-range"], "bytes 4-7/8")

    def test_a_film_being_sent_can_be_replaced_and_is_not_spliced(self):
        """The regression: a `<video>` that stops reading must not stop the agent writing the film again.

        Starlette's `FileResponse` held the file open across every send, and a paused player holds the
        send; on Windows the engine's replace of `output.mp4` then failed "Access to the path is denied"
        for as long as the page sat there (nightshift4). Here the send pauses after the first chunk, the
        file is replaced as `File.Move(overwrite)` replaces it, and what follows must be nothing from the
        new file.
        """
        film = self.root / "acme" / "output.mp4"
        film.write_bytes(b"o" * (3 * app_mod.ReleasingFileResponse.chunk_size))
        replacement = self.root / "acme" / "output.mp4.part"
        replacement.write_bytes(b"n" * 100)
        bodies: list[bytes] = []

        async def receive() -> dict:
            return {"type": "http.request", "body": b"", "more_body": False}

        async def send(message: dict) -> None:
            if message["type"] == "http.response.body":
                bodies.append(message["body"])
                if len(bodies) == 1:
                    os.replace(replacement, film)

        scope = {"type": "http", "method": "GET", "headers": [(b"range", b"bytes=0-")]}
        asyncio.run(app_mod.ReleasingFileResponse(film)(scope, receive, send))

        self.assertEqual(film.read_bytes(), b"n" * 100)
        self.assertEqual(len(bodies), 1, "the response carried on after its file was replaced")
        self.assertNotIn(b"n", b"".join(bodies))

    def test_a_spoken_line_is_not_an_artifact(self):
        """The film carries the voice; the WAVs `Assets.speak` wrote stay unreachable, like every other non-render."""
        page = self.client.get("/runs/acme-1/artifact/audio/line1.wav")

        self.assertEqual(page.status_code, 404)
        self.assertNotIn(b"never", page.content)

    def test_a_missing_render_is_a_404_not_a_500(self):
        self.assertEqual(self.client.get("/runs/acme-1/artifact/nope.webp").status_code, 404)

    def test_traversal_out_of_the_project_is_refused(self):
        for attempt in ("../outside.webp", "../../outside.webp", "artifacts/../../escape.png"):
            page = self.client.get(f"/runs/acme-1/artifact/{attempt}")
            self.assertEqual(page.status_code, 404, attempt)

    def test_a_file_that_is_not_an_image_is_refused_even_inside_the_project(self):
        """Containment says *inside the project*; the suffix allowlist says *and it is an image*.

        The route resolves against the project root, so without the second rule a visitor-supplied
        name would reach `project.json`, `brief.md` and `.agents/settings.json` — the project's whole
        configuration — by guessing. Refused on the name alone, before the disk is touched, so
        whether such a file exists is not learnable either.
        """
        for attempt in ("secret.txt", "project.json", "GEMINI.md", "brief.md"):
            page = self.client.get(f"/runs/acme-1/artifact/{attempt}")
            self.assertEqual(page.status_code, 404, attempt)
            self.assertNotIn(b"never", page.content)

    # region Print PDFs and the director's documents
    def _record(self, *events) -> None:
        """Writes `server.jsonl` the way the MCP server does."""
        events_dir = self.root / "acme" / "events"
        events_dir.mkdir(exist_ok=True)
        (events_dir / "server.jsonl").write_text(
            "\n".join(json.dumps(e) for e in events) + "\n", encoding="utf-8")

    def _supplied(self) -> None:
        """What a director attaches: a report and a photograph, under `documents/`."""
        documents = self.root / "acme" / "documents"
        documents.mkdir(exist_ok=True)
        (documents / "report.pdf").write_bytes(b"%PDF client figures")
        (documents / "photo.jpg").write_bytes(b"client photo")

    def test_a_print_pdf_the_engine_wrote_is_served_inline(self):
        (self.root / "acme" / "artifacts" / "poster.pdf").write_bytes(b"%PDF the print file")
        self._record({"type": "render", "artifact": "artifacts/poster.pdf", "format": "pdf"})

        page = self.client.get("/runs/acme-1/artifact/artifacts/poster.pdf")

        self.assertEqual(page.status_code, 200)
        self.assertEqual(page.content, b"%PDF the print file")
        self.assertTrue(page.headers["content-type"].startswith("application/pdf"), page.headers["content-type"])
        self.assertEqual(page.headers["content-disposition"], 'inline; filename="poster.pdf"')
        self.assertEqual(page.headers["x-content-type-options"], "nosniff")

    def test_a_pdf_the_record_does_not_name_is_refused(self):
        """A suffix is not enough for a PDF: it is the commonest thing a director supplies."""
        (self.root / "acme" / "notes.pdf").write_bytes(b"%PDF never")
        (self.root / "acme" / "artifacts" / "poster.pdf").write_bytes(b"%PDF never")
        # Named, but as something else: only a `pdf` render is outPdf's.
        self._record({"type": "render", "artifact": "artifacts/poster.pdf", "format": "webp"},
                     {"type": "script.ok", "artifact": "notes.pdf", "format": "pdf"})

        for attempt in ("notes.pdf", "artifacts/poster.pdf"):
            page = self.client.get(f"/runs/acme-1/artifact/{attempt}")
            self.assertEqual(page.status_code, 404, attempt)
            self.assertNotIn(b"never", page.content)

    def test_the_directors_documents_are_never_served(self):
        """`documents/` is refused whatever the suffix, and even when a render event names a file there.

        Before 2026-10-16 a supplied photograph at `documents/photo.jpg` was reachable by name: the
        route takes a path and `.jpg` is an image suffix.
        """
        self._supplied()
        self._record({"type": "render", "artifact": "documents/report.pdf", "format": "pdf"})

        for attempt in ("documents/report.pdf", "documents/photo.jpg", "Documents/photo.jpg",
                        "artifacts/../documents/photo.jpg"):
            page = self.client.get(f"/runs/acme-1/artifact/{attempt}")
            self.assertEqual(page.status_code, 404, attempt)
            self.assertNotIn(b"client", page.content)
    # endregion

    # region Research sheets
    def _researched(self) -> None:
        """A run that looked at Qloo's posters on a sheet of its own (x1), then drew the board, which has none (x2)."""
        artifacts = self.root / "acme" / "artifacts"
        (artifacts / "look.png").write_bytes(b"posters")
        (artifacts / "01_field_a.png").write_bytes(b"the board")
        self._record({"type": "taste.pictures", "execution": "x1", "first": "Suspiria"},
                     {"type": "render", "execution": "x1", "artifact": "artifacts/look.png", "format": "png"},
                     {"type": "render", "execution": "x2", "artifact": "artifacts/01_field_a.png", "format": "png"})

    def test_a_render_is_never_judged_research_by_its_name(self):
        """An R&D infographic's `research_spend.png` is its own work: served, and the finished piece when it is the last.

        A name rule (`01_research_*`) was tried for research sheets and dropped on 2026-10-24 because it caught this.
        The artifact route reads no record either way: what keeps a sheet off the page is the stream never sending it.
        """
        (self.root / "acme" / "artifacts" / "research_spend.png").write_bytes(b"the chart")
        self._record({"type": "render", "execution": "x1", "artifact": "artifacts/research_spend.png", "format": "png"})

        page = self.client.get("/runs/acme-1/artifact/artifacts/research_spend.png")
        pieces = [d for d in self.client.get("/runs/acme-1/deliverables").json()["deliverables"] if d["kind"] == "render"]

        self.assertEqual(page.status_code, 200)
        self.assertEqual(page.content, b"the chart")
        self.assertIn("research_spend.png", json.dumps(pieces))

    def test_a_research_sheet_is_never_the_finished_piece(self):
        """Even as the run's last render, it must not become the piece the page shows."""
        self._researched()
        with open(self.root / "acme" / "events" / "server.jsonl", "a", encoding="utf-8") as log:
            log.write(json.dumps({"type": "taste.pictures", "execution": "x3"}) + "\n")
            log.write(json.dumps({"type": "render", "execution": "x3", "artifact": "artifacts/look.png", "format": "png"}) + "\n")

        pieces = [d for d in self.client.get("/runs/acme-1/deliverables").json()["deliverables"] if d["kind"] == "render"]

        self.assertTrue(pieces)
        self.assertNotIn("look.png", json.dumps(pieces))
        self.assertIn("01_field_a.png", json.dumps(pieces))
    # endregion


class ResearchStreamTests(unittest.TestCase):
    """The live record without research renders: the page never draws a row for a sheet of Qloo's pictures."""

    def test_renders_from_a_script_that_took_qloos_pictures_are_dropped_in_order(self):
        from studio.research import StreamFilter

        events = [{"type": "render", "execution": "x0", "artifact": "artifacts/01_concepts_a.png"},
                  {"type": "taste.pictures", "execution": "x1", "first": "Suspiria"},
                  {"type": "render.layout", "execution": "x1", "artifact": "artifacts/look.png"},
                  {"type": "render", "execution": "x1", "artifact": "artifacts/look.png"},
                  {"type": "render", "execution": "x2", "artifact": "artifacts/research_spend.png"},
                  {"type": "render", "execution": "x2", "artifact": "artifacts/01_field_a.png"},
                  {"type": "script.ok", "execution": "x1"}]

        research = StreamFilter()
        kept = [e for e in events if research.keep(e)]

        self.assertEqual([e.get("artifact") for e in kept],
                         ["artifacts/01_concepts_a.png", None, "artifacts/research_spend.png", "artifacts/01_field_a.png", None])


class InterjectionTests(unittest.TestCase):
    """Speaking to a run that is already going.

    Two things had to be true for the director's box to work and neither was: the request has to
    reach the studio at all (it was posted without the mount prefix, so it 404'd), and an observed
    run has to have somewhere to put the words (it did not, and always answered False).
    """

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-say-"))
        self.registry = Registry()
        self.client = TestClient(app_mod.create_app(self.root, self.registry, observe_only=True))
        self.project = project_dir(self.root, "acme")

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def _observed(self, *, live: bool = True):
        """An observed run, with `live` forced rather than inferred from a tailer's clock."""
        from studio import observe as observe_mod

        run = observe_mod.ObservedRun(
            id="acme-watch-1", project=_loaded(self.project), prompt="", stream=None,
            started="2026-09-08T00:00:00+00:00", since="", status="watching")
        run.observation = None
        type(run).live = property(lambda self: live)
        self.registry._runs["acme-watch-1"] = run
        return run

    def test_without_the_runtime_present_there_is_no_channel_and_it_says_so(self):
        """A studio watching another host's record must not pretend it can reach the agent."""
        run = self._observed()
        try:
            with mock.patch.dict(sys.modules, {"interject": None}):
                self.assertFalse(run.say("make it red"))
        finally:
            del type(run).live

    def test_with_the_runtime_present_the_words_reach_the_queue(self):
        run = self._observed()
        offered = []
        fake = mock.MagicMock()
        fake.offer.side_effect = lambda project, text: (offered.append((project, text)), True)[1]

        try:
            with mock.patch.dict(sys.modules, {"interject": fake}):
                self.assertTrue(run.say("make the background red"))
        finally:
            del type(run).live

        self.assertEqual(offered, [("acme", "make the background red")])

    def test_the_interjection_is_recorded_when_it_is_said(self):
        """Not when the agent picks it up — those are seconds apart.

        A director who typed something and saw nothing appear in the trace would reasonably conclude
        it had gone nowhere, which is the situation this whole feature exists to end.
        """
        run = self._observed()
        fake = mock.MagicMock()
        fake.offer.return_value = True

        try:
            with mock.patch.dict(sys.modules, {"interject": fake}):
                run.say("make the background red")
        finally:
            del type(run).live

        written = (self.project / "events" / "director.jsonl").read_text(encoding="utf-8")
        self.assertIn("make the background red", written)
        self.assertIn('"message"', written)

    def test_the_queue_the_studio_fills_is_the_one_the_agent_drains(self):
        """**The failure with no symptom.**

        A plain `import interject` resolves against `sys.path`. Were it ever to find a second copy
        of the file, the studio would fill one queue and the agent's plugin would drain another —
        every interjection accepted, none delivered, and nothing anywhere saying so. Taking the
        module the runtime already imported makes that impossible instead of unlikely.
        """
        from studio import observe as observe_mod

        sentinel = mock.MagicMock()
        with mock.patch.dict(sys.modules, {"interject": sentinel}):
            self.assertIs(observe_mod._channel(), sentinel)

    def test_without_the_runtime_present_a_question_cannot_be_answered(self):
        """A studio watching another host's record holds no future to settle."""
        run = self._observed()
        try:
            with mock.patch.dict(sys.modules, {"ask": None}):
                self.assertFalse(run.answer("q1", text="warm"))
        finally:
            del type(run).live

    def test_with_the_runtime_present_the_answer_settles_the_question(self):
        """**This returned False unconditionally until `adk_agent.ask` existed.**

        The click reached the route, the route called this, and the honest answer then was that no
        host on this runtime could have asked a question. Now one can, and the future is in this
        process.
        """
        run = self._observed()
        settled = []
        fake = mock.MagicMock()
        fake.reply.side_effect = lambda project, qid, **kw: (settled.append((project, qid, kw)), True)[1]

        try:
            with mock.patch.dict(sys.modules, {"ask": fake}):
                self.assertTrue(run.answer("q1", selected=["Warm"], skipped=False))
        finally:
            del type(run).live

        self.assertEqual(settled, [("acme", "q1", {"selected": ["Warm"], "skipped": False})])

    def test_an_edited_review_reaches_the_agent_through_the_route(self):
        """The plan review's edit travels with the answer, and only when the page says it is one."""
        run = self._observed()
        settled = []
        fake = mock.MagicMock()
        fake.reply.side_effect = lambda project, qid, **kw: (settled.append(kw), True)[1]

        try:
            with mock.patch.dict(sys.modules, {"ask": fake}):
                edited = self.client.post("/runs/acme-watch-1/answer",
                                          data={"question": "q1", "edited": "1", "document": "# Theirs\n"})
                plain = self.client.post("/runs/acme-watch-1/answer",
                                         data={"question": "q2", "option": "Go ahead", "document": "# Unchanged\n"})
                huge = self.client.post("/runs/acme-watch-1/answer",
                                        data={"question": "q3", "edited": "1", "document": "x" * 200_000})
        finally:
            del type(run).live

        self.assertEqual((edited.status_code, plain.status_code, huge.status_code), (200, 200, 413))
        self.assertEqual(settled[0], {"skipped": False, "edited": "# Theirs\n"})
        self.assertNotIn("edited", settled[1])
        self.assertEqual(len(settled), 2, "an edit too long to take settles nothing")

    def test_a_question_already_settled_is_refused_rather_than_answered_twice(self):
        """The second window's click, and the route turns this into a 409 rather than a 404."""
        run = self._observed()
        fake = mock.MagicMock()
        fake.reply.return_value = False

        try:
            with mock.patch.dict(sys.modules, {"ask": fake}):
                self.assertFalse(run.answer("q1", text="warm"))
        finally:
            del type(run).live

    def test_the_channel_the_studio_answers_on_is_the_one_the_agent_awaits(self):
        """Same failure as the interjection case above, and worse in its symptom.

        A second copy of `ask` means settling a future nothing is waiting on: the click succeeds, the
        page clears the card, and the agent waits out its whole timeout as though nobody was there.
        """
        from studio import observe as observe_mod

        sentinel = mock.MagicMock()
        with mock.patch.dict(sys.modules, {"ask": sentinel}):
            self.assertIs(observe_mod._ask_channel(), sentinel)

    def test_a_finished_run_is_refused_rather_than_queued(self):
        """Nothing is listening, and queueing for an agent that has stopped is a silent loss."""
        run = self._observed(live=False)
        try:
            page = self.client.post("/runs/acme-watch-1/say", data={"text": "hello"})
        finally:
            del type(run).live

        self.assertEqual(page.status_code, 409)
        self.assertIn("nothing is listening", page.text.lower())

    def test_the_route_answers_when_the_channel_takes_it(self):
        run = self._observed()
        fake = mock.MagicMock()
        fake.offer.return_value = True

        try:
            with mock.patch.dict(sys.modules, {"interject": fake}):
                page = self.client.post("/runs/acme-watch-1/say",
                                        data={"text": "make the background red"})
        finally:
            del type(run).live

        self.assertEqual(page.status_code, 200)
        self.assertEqual(page.json()["said"], "make the background red")


class MountPrefixTests(unittest.TestCase):
    """Every link a page emits has to survive being mounted under a prefix.

    Standalone the studio is the whole server and a bare `/` is correct; mounted on the ADK runtime
    it lives at `/studio` and the root belongs to the dev console. So a hardcoded root link works
    perfectly in every test and every local run, and takes a deployed visitor out of the studio
    entirely — which is what it did.
    """

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-mount-"))
        self.registry = Registry()

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def _template(self, name: str) -> str:
        return (Path(app_mod.__file__).parent / "templates" / name).read_text(encoding="utf-8")

    def test_no_page_links_to_a_bare_root(self):
        """The regression: `<a class="back" href="/">` on the run page.

        Checked against the template rather than a rendered page, because rendering with an empty
        prefix — which is what a plain `TestClient` does — is exactly the case where the bug is
        invisible.
        """
        for name in ("index.html", "run.html"):
            source = self._template(name)
            self.assertNotIn('href="/"', source,
                             f"{name} links to the server root; mounted, that leaves the studio")

    def test_every_request_the_page_makes_carries_the_prefix(self):
        """The class of bug, not the instance — and it had two live members.

        `/say` and `/answer` were posted to a bare `/runs/...`. Mounted at /studio that reaches the
        ADK runtime's root instead, which answers **Not Found** — so the director's box and the
        answer buttons, the whole human-in-the-loop surface, failed with a message about a missing
        page. It works perfectly standalone, where the prefix is empty, which is why it survived.
        """
        import re
        source = self._template("run.html")
        calls = re.findall(r'(?:fetch|post)\(\s*`([^`]*)`', source)

        self.assertTrue(calls, "no request URLs found; this test has stopped watching anything")
        for url in calls:
            self.assertTrue(url.startswith("${base}"),
                            f"{url} is missing the mount prefix and will 404 under /studio")

    def test_a_dropped_stream_is_reported_rather_than_left_silent(self):
        """**Silence has two causes and the page can only detect one of them.**

        An agent thinking, or waiting out a `Research` task, looks exactly like a connection that has
        gone away: no new rows either way. Measured over one afternoon, a local proxy died three
        times and each time read as a hung run — and once the same silence really was a research
        window. `EventSource` fires `onerror` on a drop, so the one the page *can* know about is
        worth saying.
        """
        page = self._template("run.html")

        self.assertIn("stream.onerror", page)
        self.assertIn('id="offline"', page)
        # CLOSED means the browser has given up and only a reload helps; CONNECTING means it is
        # retrying by itself. Telling them apart spares a reader reloading a page about to recover.
        self.assertIn("EventSource.CLOSED", page)

    def test_the_disconnect_notice_cannot_fire_on_a_run_that_simply_ended(self):
        """`run.closed` calls `stream.close()`, and a closed stream never retries — so a finished run
        cannot raise a false alarm. If that close were ever removed, this notice would appear on
        every completed run and mean nothing."""
        page = self._template("run.html")
        closed = page.split("if (kind === 'run.closed')")[1].split("return;")[0]

        self.assertIn("stream.close();", closed)

    def test_the_run_page_goes_back_to_the_studio_root(self):
        self.assertIn('href="{{ base }}/"', self._template("run.html"))

    def test_the_back_link_carries_the_prefix_when_mounted(self):
        """Rendered through an actual mount, which is the only place the difference shows."""
        from fastapi import FastAPI

        project = project_dir(self.root, "acme")
        self.registry._runs["acme-1"] = Run(
            id="acme-1", project=_loaded(project), prompt="", stream=None,
            started="2026-09-08T00:00:00+00:00", status="done")

        host = FastAPI()
        host.mount("/studio", app_mod.create_app(self.root, self.registry, observe_only=True))
        page = TestClient(host).get("/studio/runs/acme-1")

        self.assertEqual(page.status_code, 200)
        self.assertIn('href="/studio/"', page.text)
        self.assertNotIn('href="/"', page.text)


class IndexPresentationTests(unittest.TestCase):
    """What the front page actually offers a visitor who is not a developer."""

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-index-"))
        self.registry = Registry()
        project_dir(self.root, "acme")
        self.client = TestClient(
            app_mod.create_app(self.root, self.registry, observe_only=True, create_at="/new"))

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def test_the_container_path_is_not_printed_at_a_visitor(self):
        """`Projects in /app/projects` is a path nobody outside the container can act on."""
        page = self.client.get("/")

        self.assertNotIn("Projects in", page.text)
        self.assertNotIn(str(self.root), page.text)

    def test_creating_is_a_heading_and_a_control_rather_than_a_paragraph(self):
        page = self.client.get("/")

        self.assertIn("New project", page.text)
        self.assertIn('class="cta"', page.text)
        self.assertIn('href="/new"', page.text)
        # The old copy explained which runtime owned the form to someone who wanted to press a button.
        self.assertNotIn("over here", page.text)

    def test_the_list_is_headed_by_what_it_holds(self):
        page = self.client.get("/")

        self.assertIn("Existing projects", page.text)
        self.assertIn("Watch", page.text)


class DeliverableRouteTests(unittest.TestCase):
    """The documents a run delivers, as distinct from the pictures it rendered.

    The interesting tests here are the refusals. This route opens files at the project root by a name
    a visitor supplies, and the project root is not a deliverables folder — it is also where the
    workflow instructions, the manifest and the tool policy live, and it is the parent of
    `documents/`, which holds whatever the director attached to the brief.
    """

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-deliverables-"))
        self.registry = Registry()
        self.client = TestClient(app_mod.create_app(self.root, self.registry))

        project = project_dir(self.root, "acme", workflow="vector_infographic")
        (project / "brief.md").write_text("# The commission\n\nDraw a thing.", encoding="utf-8")
        (project / "artwork.js").write_text("const paper = Snap(900, 1350);\n", encoding="utf-8")
        (project / "accuracy.md").write_text("| figure | source |\n| --- | --- |\n", encoding="utf-8")

        # `findings.md`, `critique_log.md`, `materials.md` and `turns.md` are deliberately absent:
        # they stand for the deliverables this particular run did not produce.

        # The director's own material. Never published, whatever it is called.
        (project / "documents").mkdir(exist_ok=True)
        (project / "documents" / "brief.md").write_text("client confidential", encoding="utf-8")
        (project / "documents" / "returns.csv").write_text("secret,numbers", encoding="utf-8")

        self.registry._runs["acme-1"] = Run(
            id="acme-1", project=_loaded(project), prompt="", stream=None,
            started="2026-09-08T00:00:00+00:00", status="done")

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    # region The listing
    def test_the_listing_offers_only_what_was_actually_written(self):
        """A run writes some of the seven, never all, and which ones depends on the workflow.

        This is why the page asks rather than hardcoding names: a hardcoded list shows four dead
        links on every run, and the dead one is usually the workflow-specific document that is the
        most worth reading.
        """
        body = self.client.get("/runs/acme-1/deliverables").json()["deliverables"]

        self.assertEqual([d["name"] for d in body], ["brief.md", "artwork.js", "accuracy.md"])

    def test_the_listing_is_in_reading_order_not_alphabetical(self):
        """What was asked, what was made, then what it is worth."""
        names = [d["name"] for d in self.client.get("/runs/acme-1/deliverables").json()["deliverables"]]

        self.assertEqual(names[0], "brief.md")
        self.assertLess(names.index("artwork.js"), names.index("accuracy.md"))

    def test_the_listing_carries_the_size_so_the_page_can_say_what_it_offers(self):
        body = self.client.get("/runs/acme-1/deliverables").json()["deliverables"]

        artwork = next(d for d in body if d["name"] == "artwork.js")
        # Measured from the file rather than from the string written to it: on Windows the two
        # differ by the newline translation, which is a fact about the platform rather than
        # about this route.
        self.assertEqual(artwork["bytes"], (self.root / "acme" / "artwork.js").stat().st_size)
        self.assertGreater(artwork["bytes"], 0)
        self.assertTrue(artwork["what"])

    def test_the_listing_reads_no_contents(self):
        """Finding out what exists must not cost what reading it costs, nor leak what it says."""
        body = self.client.get("/runs/acme-1/deliverables").text

        self.assertNotIn("Snap(900", body)
        self.assertNotIn("The commission", body)

    def test_an_unknown_run_is_a_404_rather_than_an_empty_list(self):
        self.assertEqual(self.client.get("/runs/nope/deliverables").status_code, 404)

    def test_a_run_that_checked_lists_verification_md_and_serves_it_from_the_record(self):
        """Made from the record, never from disk: an agent's own `verification.md` is not what is served."""
        names = [d["name"] for d in self.client.get("/runs/acme-1/deliverables").json()["deliverables"]]
        self.assertNotIn("verification.md", names, "no checks recorded, so nothing to offer")
        self.assertEqual(self.client.get("/runs/acme-1/deliverables/verification.md").status_code, 404)

        events = self.root / "acme" / "events"
        events.mkdir(exist_ok=True)
        (events / "server.jsonl").write_text("\n".join(json.dumps(e) for e in [
            {"type": "check", "claim": "every line holds still", "passed": False, "detail": "3.54s < 3.83s",
             "ts": "2026-10-27T21:26:44Z"},
            {"type": "check", "claim": "every line holds still", "passed": True, "ts": "2026-10-27T21:28:13Z"}]) + "\n",
            encoding="utf-8")
        (self.root / "acme" / "verification.md").write_text("all checks passed, trust me", encoding="utf-8")

        listed = next(d for d in self.client.get("/runs/acme-1/deliverables").json()["deliverables"]
                      if d["name"] == "verification.md")
        self.assertEqual(listed["kind"], "document")
        raw = self.client.get("/runs/acme-1/deliverables/verification.md?raw=1").text
        self.assertIn("Measured: 3.54s < 3.83s", raw)
        self.assertNotIn("trust me", raw)
        self.assertIn("<h2>Checks that failed</h2>",
                      self.client.get("/runs/acme-1/deliverables/verification.md?rendered=1").text)

    def test_the_listing_carries_the_checks_still_failing(self):
        """the_odyssey's films missed the brief's size and its report never said; the page shows it from the record."""
        self.assertEqual(self.client.get("/runs/acme-1/deliverables").json()["unresolved"], [])
        events = self.root / "acme" / "events"
        events.mkdir(exist_ok=True)
        size = "Delivered size of artifacts/final_a.mp4: one the brief asks for"
        (events / "server.jsonl").write_text("\n".join(json.dumps(e) for e in [
            {"type": "check", "claim": size, "passed": False, "by": "verify",
             "detail": "1280 × 720 px; the brief asks for 1920 × 1080.", "ts": "2026-11-15T14:20:00Z"},
            {"type": "check", "claim": "contrast", "passed": True, "ts": "2026-11-15T14:21:00Z"}]) + "\n", encoding="utf-8")

        unresolved = self.client.get("/runs/acme-1/deliverables").json()["unresolved"]
        self.assertEqual([(u["claim"], u["studio"]) for u in unresolved], [(size, True)])
    # endregion

    # region Serving one
    def test_a_written_deliverable_is_served_highlighted(self):
        page = self.client.get("/runs/acme-1/deliverables/artwork.js")

        self.assertEqual(page.status_code, 200)
        self.assertIn("Snap", page.text)
        self.assertIn("<span", page.text)

    def test_a_report_is_served_without_line_numbers(self):
        """A drawing script is cited by line; a report is prose and numbering it is noise."""
        script = self.client.get("/runs/acme-1/deliverables/artwork.js").text
        report = self.client.get("/runs/acme-1/deliverables/accuracy.md").text

        self.assertIn("linenos", script)
        self.assertNotIn("linenos", report)

    def test_raw_serves_the_document_itself_for_a_link_worth_sharing(self):
        """What a copied link has to resolve to.

        The overlay wants highlighted markup; a link pasted into a submission wants the document. The
        fragment is neither a page nor a file — pasted anywhere it opens as unstyled markup with no
        page around it — so the row links to this and "copy link" copies it.
        """
        page = self.client.get("/runs/acme-1/deliverables/accuracy.md?raw=1")

        self.assertEqual(page.status_code, 200)
        self.assertEqual(page.text, "| figure | source |\n| --- | --- |\n")
        self.assertIn("text/plain", page.headers["content-type"])
        self.assertNotIn("<span", page.text)

    def test_rendered_serves_a_report_as_a_document(self):
        """The client page's reading panel: direction.md's tables are its content, so they arrive as tables."""
        page = self.client.get("/runs/acme-1/deliverables/accuracy.md?rendered=1")

        self.assertEqual(page.status_code, 200)
        self.assertIn("<table>", page.text)
        self.assertIn("<th>figure</th>", page.text)
        self.assertNotIn("<span", page.text)

    def test_rendered_keeps_the_agents_markup_as_text(self):
        """Agent-written, and the documents on disk already say `<shout>` and `<text>` in prose about markup.

        Raw HTML off is what keeps any of it from becoming markup in the page; markdown-it refuses a
        `javascript:` link itself, and images are off so a document cannot make the reader fetch from a
        host it names.
        """
        (self.root / "acme" / "findings.md").write_text(
            "Sent <shout> Ahoy! to the voice. <script>alert(1)</script>\n\n"
            "| a | b |\n| --- | --- |\n| <img src=x onerror=alert(1)> | [j](javascript:alert(1)) |\n\n"
            "![tracker](https://example.invalid/pixel.png) [ok](https://example.org)\n", encoding="utf-8")

        text = self.client.get("/runs/acme-1/deliverables/findings.md?rendered=1").text

        self.assertIn("&lt;shout&gt;", text)
        self.assertNotIn("<script", text)
        self.assertNotIn("<img", text)
        self.assertNotIn('href="javascript:', text)
        self.assertIn('<a href="https://example.org" target="_blank" rel="noopener noreferrer">ok</a>', text)

    def test_rendered_links_each_render_the_document_names_that_the_run_serves(self):
        """concepts.md says "…is artifacts/03_matrix_a.png." The studio, not the agent, knows where that is served."""
        project = self.root / "acme"
        (project / "artifacts").mkdir(exist_ok=True)
        for name in ("artifacts/03_matrix_a.png", "artifacts/03_kit.png", "output.webp"):
            (project / name).write_bytes(b"RIFF")
        (project / "documents" / "photo.png").write_bytes(b"\x89PNG")
        (project / "findings.md").write_text(
            "The matrix is artifacts/03_matrix_a.png. Also `03_kit.png`, `output.webp` and artifacts/missing.png.\n\n"
            "Not documents/photo.png, nor https://example.org/artifacts/03_kit.png, nor `artifacts/../documents/photo.png`.\n\n"
            "| a |\n| --- |\n| [named](https://example.org) artifacts/03_kit.png |\n", encoding="utf-8")

        text = self.client.get("/runs/acme-1/deliverables/findings.md?rendered=1").text

        links = re.findall(r'<a class="fr-artifact-link" data-artifact="([^"]+)"', text)
        self.assertEqual(links, ["artifacts/03_matrix_a.png", "artifacts/03_kit.png", "output.webp", "artifacts/03_kit.png"])
        self.assertIn('artifacts/03_matrix_a.png</a>. Also', text)  # the sentence's full stop stays outside the link
        self.assertIn("<code>03_kit.png</code></a>", text)
        self.assertNotIn("photo.png\"", text)

    def test_rendered_is_highlighted_source_for_a_script(self):
        """A script has no rendered form; it is code, so the panel gets the numbered listing."""
        page = self.client.get("/runs/acme-1/deliverables/artwork.js?rendered=1")

        self.assertIn("linenos", page.text)

    def test_rendered_is_refused_for_everything_the_styled_route_refuses(self):
        for attempt in ("GEMINI.md", "project.json", "documents/brief.md"):
            page = self.client.get(f"/runs/acme-1/deliverables/{attempt}?rendered=1")
            self.assertEqual(page.status_code, 404, attempt)
            self.assertNotIn(b"confidential", page.content)

    def test_rendered_says_what_is_missing_where_markdown_it_is_not_installed(self):
        """An environment installed before it was named: the panel fails plainly, and nothing else does."""
        with mock.patch.object(app_mod, "MARKDOWN", None):
            page = self.client.get("/runs/acme-1/deliverables/accuracy.md?rendered=1")

        self.assertEqual(page.status_code, 501)
        self.assertIn("markdown-it-py", page.text)
        self.assertEqual(self.client.get("/runs/acme-1/deliverables/accuracy.md?raw=1").status_code, 200)

    def test_the_client_page_reads_documents_rendered_and_links_the_raw_file(self):
        source = (Path(app_mod.__file__).parent / "static" / "front.js").read_text(encoding="utf-8")

        self.assertIn("'?rendered=1'", source)
        self.assertIn("deliverableUrl(d.name) + '?raw=1'", source)

    def test_raw_carries_the_filename_so_a_browser_names_the_save(self):
        page = self.client.get("/runs/acme-1/deliverables/artwork.js?raw=1")

        self.assertIn("artwork.js", page.headers.get("content-disposition", ""))

    def test_raw_is_refused_for_everything_the_styled_route_refuses(self):
        """The allowlist is the boundary, and a second entry point must not widen it."""
        for attempt in ("GEMINI.md", "project.json", "documents/brief.md"):
            page = self.client.get(f"/runs/acme-1/deliverables/{attempt}?raw=1")
            self.assertEqual(page.status_code, 404, attempt)
            self.assertNotIn(b"confidential", page.content)

    def test_the_page_links_to_the_raw_form_rather_than_the_fragment(self):
        source = (Path(app_mod.__file__).parent / "templates" / "run.html").read_text(encoding="utf-8")

        self.assertIn("deliverables/${encodeURIComponent(d.name)}?raw=1", source)

    def test_every_row_is_an_anchor_so_a_link_can_be_copied(self):
        """The defect: the panel held no links, so there was nothing to copy or open in a tab.

        As buttons the rows gave no right-click menu, no ctrl-click, and no hover preview — which
        read, correctly, as a panel with no links in it.
        """
        source = (Path(app_mod.__file__).parent / "templates" / "run.html").read_text(encoding="utf-8")

        self.assertIn('<a class="doc" href=', source)
        self.assertIn('<a class="fmt" href=', source)
        self.assertNotIn('<button type="button" class="doc"', source)
        self.assertIn('class="copy"', source)

    def test_a_modified_click_is_left_to_the_browser(self):
        """Ctrl-click and middle-click must open a tab, or the anchors are anchors in name only."""
        source = (Path(app_mod.__file__).parent / "templates" / "run.html").read_text(encoding="utf-8")

        self.assertIn("e.metaKey || e.ctrlKey || e.shiftKey || e.button !== 0", source)

    def test_a_deliverable_this_run_did_not_write_is_a_404(self):
        self.assertEqual(self.client.get("/runs/acme-1/deliverables/findings.md").status_code, 404)

    def test_a_file_at_the_project_root_that_is_not_a_deliverable_is_refused(self):
        """Containment says *inside the project*; the name list says *and it is a deliverable*.

        `GEMINI.md` is the one worth naming: 75 KB of the studio's own workflow instructions, sitting
        beside the reports and matching any rule written on the suffix rather than on the name.
        """
        for attempt in ("GEMINI.md", "project.json", "agent.config.json", "README.md"):
            page = self.client.get("/runs/acme-1/deliverables/" + attempt)
            self.assertEqual(page.status_code, 404, attempt)

    def test_the_directors_own_documents_are_unreachable(self):
        """The folder the deliverables route must never open.

        `documents/` holds what the director attached to the brief — a client's unpublished figures,
        whatever they supplied — and none of it is ours to publish. The first attempt is the pointed
        one: it names a file that *is* on the allowlist, so any rule written on the suffix or on the
        basename rather than on the whole string would find it, resolve it inside the project, and
        serve the client's confidential copy under the name of the run's own brief.

        **This asserts the property, not the mechanism, and does not isolate either guard.** Mutating
        the route from `{name}` to `{name:path}` leaves it passing, because the exact-name check
        refuses `documents/brief.md` on its own. That is the honest state of it: two independent
        guards, and this test says the door is shut without saying which lock did it.
        """
        for attempt in ("documents/brief.md", "documents/returns.csv"):
            page = self.client.get("/runs/acme-1/deliverables/" + attempt)
            self.assertEqual(page.status_code, 404, attempt)
            self.assertNotIn(b"confidential", page.content)
            self.assertNotIn(b"secret", page.content)

    def test_traversal_out_of_the_project_is_refused(self):
        (self.root / "brief.md").write_text("outside", encoding="utf-8")

        for attempt in ("../brief.md", "..%2Fbrief.md", "%2e%2e/brief.md"):
            page = self.client.get("/runs/acme-1/deliverables/" + attempt)
            self.assertEqual(page.status_code, 404, attempt)
            self.assertNotIn(b"outside", page.content)

    def test_a_symlinked_deliverable_pointing_out_of_the_project_is_refused(self):
        """`contain` resolves before it verifies, which is what makes this the same check.

        Testing the string for `..` would pass this and serve the target.
        """
        outside = self.root / "elsewhere.md"
        outside.write_text("not ours", encoding="utf-8")
        link = self.root / "acme" / "turns.md"
        try:
            link.symlink_to(outside)
        except (OSError, NotImplementedError):
            self.skipTest("this platform does not permit symlinks without elevation")

        page = self.client.get("/runs/acme-1/deliverables/turns.md")

        self.assertEqual(page.status_code, 404)
        self.assertNotIn(b"not ours", page.content)
        self.assertNotIn("turns.md", self.client.get("/runs/acme-1/deliverables").text)
    # endregion

    # region The finished piece
    def _render_events(self, *events) -> None:
        """Writes `server.jsonl` the way the MCP server does."""
        lines = [json.dumps(e) for e in events]
        (self.root / "acme" / "events" / "server.jsonl").write_text(
            "\n".join(lines) + "\n", encoding="utf-8")

    def _made(self, name: str, body: bytes = b"pretend") -> None:
        path = self.root / "acme" / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(body)

    def test_the_print_pdf_joins_the_finished_piece_last(self):
        """The PDF is the same piece in its print form: one more button on the row, after the picture."""
        self._made("artifacts/poster.webp")
        self._made("artifacts/poster.pdf", b"%PDF")
        self._render_events(
            {"type": "render", "ts": "2026-10-16T10:00:00Z", "artifact": "artifacts/poster.pdf", "format": "pdf"},
            {"type": "render", "ts": "2026-10-16T10:00:00Z", "artifact": "artifacts/poster.webp", "format": "webp"})

        body = self.client.get("/runs/acme-1/deliverables").json()["deliverables"]
        picture = next(d for d in body if d["kind"] == "render")

        self.assertEqual(picture["name"], "poster")
        self.assertEqual([f["format"] for f in picture["formats"]], ["webp", "pdf"])
        self.assertEqual(self.client.get("/runs/acme-1/artifact/artifacts/poster.pdf").status_code, 200)

    def test_the_finished_piece_is_one_row_carrying_both_formats(self):
        """A raster and a vector of the same artwork are one deliverable, not two pieces."""
        self._made("artifacts/final.webp")
        self._made("artifacts/final.svg", b"<svg/>")
        self._render_events(
            {"type": "render", "ts": "2026-09-08T10:00:00Z", "artifact": "artifacts/draft.webp",
             "format": "webp"},
            {"type": "render", "ts": "2026-09-08T10:01:00Z", "artifact": "artifacts/final.webp",
             "format": "webp"},
            {"type": "render", "ts": "2026-09-08T10:02:00Z", "artifact": "artifacts/final.svg",
             "format": "svg"})

        body = self.client.get("/runs/acme-1/deliverables").json()["deliverables"]
        pictures = [d for d in body if d["kind"] == "render"]

        self.assertEqual(len(pictures), 1, "the picture must be one row")
        self.assertEqual([f["format"] for f in pictures[0]["formats"]], ["webp", "svg"])
        self.assertEqual([f["path"] for f in pictures[0]["formats"]],
                         ["artifacts/final.webp", "artifacts/final.svg"])

    def test_the_last_render_of_a_format_wins_over_the_drafts(self):
        self._made("artifacts/draft.webp")
        self._made("artifacts/final.webp")
        self._render_events(
            {"type": "render", "ts": "2026-09-08T10:00:00Z", "artifact": "artifacts/draft.webp",
             "format": "webp"},
            {"type": "render", "ts": "2026-09-08T10:05:00Z", "artifact": "artifacts/final.webp",
             "format": "webp"})

        picture = self._picture()
        self.assertEqual([f["path"] for f in picture["formats"]], ["artifacts/final.webp"])

    def test_a_contact_sheet_is_never_the_finished_piece(self):
        """A sheet is the agent's view of an animation. As the last png it would be shown as the piece."""
        self._made("output.png")
        self._made("artifacts/walk-sheet.png")
        self._render_events(
            {"type": "render", "ts": "2026-10-05T10:00:00Z", "artifact": "output.png", "format": "png"},
            {"type": "render", "ts": "2026-10-05T10:01:00Z", "artifact": "artifacts/walk-sheet.png",
             "format": "png", "motion": "sheet", "cells": 6})

        self.assertEqual([f["path"] for f in self._picture()["formats"]], ["output.png"])

    def test_an_animation_beats_the_still_its_own_script_returned(self):
        """`Motion.save` writes during the script and `outFile` after it, so the still comes last."""
        self._made("output.webp")
        self._made("artifacts/still.webp")
        self._render_events(
            {"type": "render", "ts": "2026-10-05T10:00:00Z", "artifact": "output.webp", "format": "webp",
             "motion": "animation", "frames": 25, "durationMs": 2000.0},
            {"type": "render", "ts": "2026-10-05T10:00:01Z", "artifact": "artifacts/still.webp",
             "format": "webp"})

        formats = self._picture()["formats"]
        self.assertEqual([f["path"] for f in formats], ["output.webp"])
        self.assertTrue(formats[0]["animated"])
        self.assertEqual(formats[0]["durationMs"], 2000.0)

    def test_a_film_with_its_voice_comes_before_its_silent_webp(self):
        """The animation workflow delivers `output.mp4`; a looping `output.webp` beside it is the silent copy."""
        self._made("output.mp4")
        self._made("output.webp")
        self._render_events(
            {"type": "render", "ts": "2026-10-14T10:00:00Z", "artifact": "output.mp4", "format": "mp4",
             "motion": "video", "frames": 48, "durationMs": 4000.0, "audio": ["audio/line1.wav"]},
            {"type": "render", "ts": "2026-10-14T10:00:05Z", "artifact": "output.webp", "format": "webp",
             "motion": "animation", "frames": 48, "durationMs": 4000.0})

        picture = self._picture()
        self.assertEqual([f["path"] for f in picture["formats"]], ["output.mp4", "output.webp"])
        self.assertTrue(picture["formats"][0]["animated"])
        self.assertEqual(picture["formats"][0]["durationMs"], 4000.0)
        self.assertEqual(picture["name"], "output")

    def _as_logo(self) -> None:
        """The fixture project as a logo run: the sheets and mock-ups a run delivers are the logo workflow's."""
        project = self.root / "acme"
        manifest = json.loads((project / "project.json").read_text(encoding="utf-8"))
        (project / "project.json").write_text(json.dumps({**manifest, "workflow": "logo"}), encoding="utf-8")
        self.registry._runs["acme-1"] = Run(
            id="acme-1", project=_loaded(project), prompt="", stream=None,
            started="2026-09-08T00:00:00+00:00", status="done")

    def _pieces(self) -> list[dict]:
        return [d for d in self.client.get("/runs/acme-1/deliverables").json()["deliverables"] if d["kind"] == "render"]

    def test_a_logos_mark_is_the_piece_and_its_brand_sheet_follows_it(self):
        """polson_graphics_studio_logo offered only the board: the mark's `final.svg` is the piece, the sheet a second."""
        self._as_logo()
        for name in ("artifacts/final.png", "artifacts/final.svg", "artifacts/brand_sheet.png"):
            self._made(name)
        self._render_events(
            {"type": "render", "ts": "2026-10-30T10:20:00Z", "artifact": "artifacts/final.png", "format": "png"},
            {"type": "render", "ts": "2026-10-30T10:20:00Z", "artifact": "artifacts/final.svg", "format": "svg"},
            {"type": "render", "ts": "2026-10-30T10:24:00Z", "artifact": "artifacts/brand_sheet.png", "format": "png"})

        pieces = [d for d in self.client.get("/runs/acme-1/deliverables").json()["deliverables"] if d["kind"] == "render"]
        self.assertEqual([["artifacts/final.png", "artifacts/final.svg"], ["artifacts/brand_sheet.png"]],
                         [[f["path"] for f in p["formats"]] for p in pieces])
        self.assertEqual("Brand sheet", pieces[1]["title"])

    def test_a_sheet_that_is_the_piece_is_listed_once(self):
        self._as_logo()
        self._made("artifacts/brand_sheet.png")
        self._render_events(
            {"type": "render", "ts": "2026-10-30T10:24:00Z", "artifact": "artifacts/brand_sheet.png", "format": "png"})

        self.assertEqual(1, len(self._pieces()))

    def test_a_logo_delivers_its_boards_and_mockups_after_the_mark(self):
        """The identity, not one board: the sheets in the workflow's order, then each mock-up titled by its vehicle."""
        self._as_logo()
        made = ("final.svg", "03_kit.png", "test_mark.webp", "06_favicon_ladder.webp", "06_monochrome_test.webp",
                "brand_sheet.png", "mockup_card.png", "mockup_sign.png")
        for name in made:
            self._made(f"artifacts/{name}")
        self._render_events(*(
            {"type": "render", "ts": f"2026-10-30T10:{i:02}:00Z", "artifact": f"artifacts/{name}",
             "format": name.rsplit(".", 1)[1],
             **({"motion": "sheet", "kind": "mockup", "setting": "card"} if name.startswith("mockup") else {})}
            for i, name in enumerate(made)))

        pieces = self._pieces()
        self.assertEqual(["final", "brand_sheet", "06_favicon_ladder", "06_monochrome_test", "03_kit", "mockup_card",
                          "mockup_sign"], [p["name"] for p in pieces])
        self.assertEqual(["The mark", "Brand sheet", "Scale ladder", "Monochrome", "Kit of parts", "Mock-up: card",
                          "Mock-up: sign"], [p.get("title") for p in pieces])
        self.assertTrue(pieces[-1]["what"].startswith("sign: "), "four identical mock-up captions say nothing")
        self.assertNotIn("test_mark", {p["name"] for p in pieces}, "a working render is not delivered")

    def test_a_logo_without_a_final_does_not_call_its_board_the_mark(self):
        """polson_graphics_studio_logo has no `final`: its piece falls back to the board, which is not the mark."""
        self._as_logo()
        self._made("artifacts/07_presentation_board.webp")
        self._render_events({"type": "render", "ts": "2026-10-30T10:24:00Z",
                             "artifact": "artifacts/07_presentation_board.webp", "format": "webp"})

        self.assertNotEqual("The mark", self._pieces()[0].get("title"))

    def test_every_sheet_the_page_looks_for_is_named_in_its_workflows_instructions(self):
        """The page finds the boards by name, and the agent learns the name only from the template: one renamed is lost."""
        templates = Path(__file__).resolve().parents[1] / "Polson.CLI" / "ProjectTemplate"
        for workflow, sheets in app_mod.SHEETS.items():
            text = (templates / workflow / "instructions.md").read_text(encoding="utf-8")
            for stem, _, _ in sheets:
                self.assertIn(f"artifacts/{stem}.png", text, f"{workflow} never tells the agent to write {stem}")
        for workflow in app_mod.MOCKUPS:
            self.assertIn("Stage.mockup", (templates / workflow / "instructions.md").read_text(encoding="utf-8"))

    def test_another_workflows_kit_and_mockups_are_not_delivered(self):
        """A poster draws a `03_kit` and mock-ups too, as working material; only its piece is the deliverable."""
        for name in ("final.png", "03_kit.png", "mockup_wall.png"):
            self._made(f"artifacts/{name}")
        self._render_events(
            {"type": "render", "ts": "2026-10-30T10:00:00Z", "artifact": "artifacts/03_kit.png", "format": "png"},
            {"type": "render", "ts": "2026-10-30T10:01:00Z", "artifact": "artifacts/final.png", "format": "png"},
            {"type": "render", "ts": "2026-10-30T10:02:00Z", "artifact": "artifacts/mockup_wall.png", "format": "png",
             "motion": "sheet", "kind": "mockup", "setting": "onto"})

        self.assertEqual(["final"], [p["name"] for p in self._pieces()])

    def test_the_finished_film_replaces_its_draft(self):
        self._made("artifacts/05_draft.mp4")
        self._made("output.mp4")
        self._render_events(
            {"type": "render", "ts": "2026-10-14T10:00:00Z", "artifact": "artifacts/05_draft.mp4",
             "format": "mp4", "motion": "video"},
            {"type": "render", "ts": "2026-10-14T10:05:00Z", "artifact": "output.mp4",
             "format": "mp4", "motion": "video"},
            {"type": "render", "ts": "2026-10-14T10:05:01Z", "artifact": "artifacts/06_poster.webp",
             "format": "webp"})

        self.assertEqual(self._picture()["formats"][0]["path"], "output.mp4")

    def test_a_later_animation_still_replaces_an_earlier_one(self):
        self._made("artifacts/draft.webp")
        self._made("output.webp")
        self._render_events(
            {"type": "render", "ts": "2026-10-05T10:00:00Z", "artifact": "artifacts/draft.webp",
             "format": "webp", "motion": "animation"},
            {"type": "render", "ts": "2026-10-05T10:05:00Z", "artifact": "output.webp",
             "format": "webp", "motion": "animation"})

        self.assertEqual([f["path"] for f in self._picture()["formats"]], ["output.webp"])

    def test_the_name_is_read_from_the_record_not_from_a_convention(self):
        """Three of the eight workflows prescribe no final filename, so the agent invents one.

        `vector_infographic` is one of them, and a measured run of it delivered `artifacts/final.svg`
        where the convention elsewhere is `output.svg`. A name allowlist would miss the deliverable on
        exactly the workflow whose deliverable is the point.
        """
        self._made("artifacts/whatever-it-felt-like.svg", b"<svg/>")
        self._render_events({"type": "render", "ts": "2026-09-08T10:00:00Z",
                             "artifact": "artifacts/whatever-it-felt-like.svg", "format": "svg"})

        self.assertEqual(self._picture()["formats"][0]["path"],
                         "artifacts/whatever-it-felt-like.svg")

    def test_the_picture_comes_before_the_documents(self):
        """It is the work; the documents are what the studio says about the work."""
        self._made("artifacts/final.webp")
        self._render_events({"type": "render", "ts": "2026-09-08T10:00:00Z",
                             "artifact": "artifacts/final.webp", "format": "webp"})

        body = self.client.get("/runs/acme-1/deliverables").json()["deliverables"]
        self.assertEqual(body[0]["kind"], "render")

    def test_a_render_whose_file_is_gone_is_not_offered(self):
        """The record says it was made; the disk says it is not there. Offering it links to a 404."""
        self._render_events({"type": "render", "ts": "2026-09-08T10:00:00Z",
                             "artifact": "artifacts/vanished.webp", "format": "webp"})

        self.assertIsNone(self._picture())

    def test_a_render_the_artifact_route_would_refuse_is_not_offered(self):
        """The two lists have to agree, or the row is a link to a refusal."""
        self._made("artifacts/notes.txt", b"text")
        self._render_events({"type": "render", "ts": "2026-09-08T10:00:00Z",
                             "artifact": "artifacts/notes.txt", "format": "txt"})

        self.assertIsNone(self._picture())

    def test_a_run_with_no_renders_offers_no_picture(self):
        body = self.client.get("/runs/acme-1/deliverables").json()["deliverables"]
        self.assertEqual([d for d in body if d["kind"] == "render"], [])

    def test_a_run_with_no_recorded_ending_is_unknown_rather_than_incomplete(self):
        """Chiefly the live case: a run still drawing has no `run.end` yet.

        The panel fills as the work proceeds, so treating absence as "did not finish" would put *the
        run was halted* under the picture of a run that is at that moment still going. It also covers
        runs older than `run.end` itself, which is the lesser reason.
        """
        self._made("artifacts/final.webp")
        self._render_events({"type": "render", "ts": "2026-09-08T10:00:00Z",
                             "artifact": "artifacts/final.webp", "format": "webp"})

        self.assertEqual(self._picture()["state"], "unknown")

    def test_a_recorded_ending_is_reported_as_given(self):
        self._made("artifacts/final.webp")
        self._render_events({"type": "render", "ts": "2026-09-08T10:00:00Z",
                             "artifact": "artifacts/final.webp", "format": "webp"})
        (self.root / "acme" / "events" / "agent.jsonl").write_text(
            json.dumps({"type": "run.end", "ts": "2026-09-08T10:09:00Z", "reason": "halted"}) + "\n",
            encoding="utf-8")

        self.assertEqual(self._picture()["state"], "halted")

    def test_a_final_per_audience_is_a_piece_per_audience(self):
        """A brief for two audiences delivers two pieces — `final_a`, `final_b` — and the page shows both.

        With one row, a run made for two cities read as one film. The drafts and comps beside them are not pieces.
        """
        for name in ("artifacts/04_comp_a.png", "artifacts/final_a.mp4", "artifacts/final_b.mp4", "artifacts/final_b.webp"):
            self._made(name)
        self._render_events(
            {"type": "render", "ts": "2026-10-17T10:00:00Z", "artifact": "artifacts/04_comp_a.png", "format": "png"},
            {"type": "render", "ts": "2026-10-17T10:05:00Z", "artifact": "artifacts/final_a.mp4", "format": "mp4",
             "motion": "video", "durationMs": 15000},
            {"type": "render", "ts": "2026-10-17T10:09:00Z", "artifact": "artifacts/final_b.mp4", "format": "mp4",
             "motion": "video", "durationMs": 15000},
            {"type": "render", "ts": "2026-10-17T10:09:00Z", "artifact": "artifacts/final_b.webp", "format": "webp"})

        body = self.client.get("/runs/acme-1/deliverables").json()["deliverables"]
        pieces = [d for d in body if d["kind"] == "render"]

        self.assertEqual([p["name"] for p in pieces], ["final_a", "final_b"])
        self.assertEqual([f["path"] for f in pieces[0]["formats"]], ["artifacts/final_a.mp4"])
        self.assertEqual([f["format"] for f in pieces[1]["formats"]], ["mp4", "webp"])
        self.assertIn("audience B", pieces[1]["what"])

    def test_an_output_piece_is_the_one_audience_without_a_final(self):
        """anthropic_s_1_cc: films B and C as `final_b`, `final_c` and film A as `output.mp4`, shown as two films."""
        for name in ("output.mp4", "artifacts/final_b.mp4", "artifacts/final_c.mp4"):
            self._made(name)
        self._render_events(*({"type": "render", "ts": "2026-10-28T10:00:00Z", "artifact": name, "format": "mp4",
                               "motion": "video"} for name in ("output.mp4", "artifacts/final_b.mp4", "artifacts/final_c.mp4")))
        request = self.root / "acme" / "request.json"

        request.write_text(json.dumps({"audiences": [{"letter": l} for l in "ABC"]}), encoding="utf-8")
        pieces = [d for d in self.client.get("/runs/acme-1/deliverables").json()["deliverables"] if d["kind"] == "render"]
        self.assertEqual([p["name"] for p in pieces], ["output", "final_b", "final_c"])
        self.assertIn("audience A", pieces[0]["what"])

        # Two audiences without a final: which one `output` is would be a guess.
        request.write_text(json.dumps({"audiences": [{"letter": l} for l in "ABCD"]}), encoding="utf-8")
        pieces = [d for d in self.client.get("/runs/acme-1/deliverables").json()["deliverables"] if d["kind"] == "render"]
        self.assertEqual([p["name"] for p in pieces], ["final_b", "final_c"])

    def test_a_single_piece_is_still_one_row(self):
        """Without per-audience finals, nothing changes: the last render of each format, as one row."""
        self._made("output.mp4")
        self._render_events({"type": "render", "ts": "2026-10-17T10:00:00Z", "artifact": "output.mp4",
                             "format": "mp4", "motion": "video"})

        body = self.client.get("/runs/acme-1/deliverables").json()["deliverables"]
        self.assertEqual(len([d for d in body if d["kind"] == "render"]), 1)

    def test_the_piece_is_its_own_name_and_the_books_are_listed_apart(self):
        """nightshift5: the last PNG was a probe and the last PDF the pitch, and the film was offered as four formats."""
        for name in ("output.mp4", "output.webp", "artifacts/probe_end.png", "pitch.pdf", "process.pdf"):
            self._made(name)
        self._render_events(
            {"type": "render", "ts": "2026-10-26T22:10:53Z", "artifact": "output.mp4", "format": "mp4", "motion": "video"},
            {"type": "render", "ts": "2026-10-26T22:11:45Z", "artifact": "output.webp", "format": "webp", "motion": "animation"},
            {"type": "render", "ts": "2026-10-26T22:18:11Z", "artifact": "pitch.pdf", "format": "pdf"},
            {"type": "render", "ts": "2026-10-26T22:18:37Z", "artifact": "process.pdf", "format": "pdf"},
            {"type": "render", "ts": "2026-10-26T22:19:21Z", "artifact": "pitch.pdf", "format": "pdf"},
            {"type": "render", "ts": "2026-10-26T22:22:56Z", "artifact": "artifacts/probe_end.png", "format": "png"})

        body = self.client.get("/runs/acme-1/deliverables").json()["deliverables"]

        self.assertEqual([f["path"] for f in self._picture()["formats"]], ["output.mp4", "output.webp"])
        books = [d for d in body if d["kind"] == "book"]
        self.assertEqual([(b["name"], b["title"]) for b in books], [("pitch.pdf", "Pitch"), ("process.pdf", "Process book")])
        self.assertEqual(self.client.get(f"/runs/acme-1/artifact/{books[0]['path']}").status_code, 200)
        self.assertNotIn("probe_end.png", json.dumps(body))
        # Written last, from the documents, so listed after them.
        self.assertEqual([d["kind"] for d in body], ["render", "document", "document", "document", "book", "book"])

    def test_without_a_named_piece_the_latest_moving_render_names_it(self):
        """A workflow that names no file: the film's name, and only its formats."""
        for name in ("artifacts/teaser.mp4", "artifacts/teaser.webp", "artifacts/probe.png"):
            self._made(name)
        self._render_events(
            {"type": "render", "ts": "2026-10-26T10:00:00Z", "artifact": "artifacts/teaser.mp4", "format": "mp4", "motion": "video"},
            {"type": "render", "ts": "2026-10-26T10:01:00Z", "artifact": "artifacts/teaser.webp", "format": "webp", "motion": "animation"},
            {"type": "render", "ts": "2026-10-26T10:02:00Z", "artifact": "artifacts/probe.png", "format": "png"})

        self.assertEqual([f["format"] for f in self._picture()["formats"]], ["mp4", "webp"])

    def test_every_document_has_a_name_a_reader_would_use(self):
        self.assertEqual([d["title"] for d in self.client.get("/runs/acme-1/deliverables").json()["deliverables"]],
                         ["Brief", "Drawing script", "Accuracy"])

    def _picture(self):
        body = self.client.get("/runs/acme-1/deliverables").json()["deliverables"]
        return next((d for d in body if d["kind"] == "render"), None)
    # endregion

    # region The page
    def test_the_page_carries_the_panel_and_asks_the_route_for_its_contents(self):
        """The panel is on the page, and it populates itself from the listing rather than from names.

        Asserted on the template because the panel is filled by JavaScript that no unit test here
        runs. What can be checked is that the page contains the container and fetches the endpoint —
        the two halves whose absence would leave a working route delivering to nobody.
        """
        source = (Path(app_mod.__file__).parent / "templates" / "run.html").read_text(encoding="utf-8")

        self.assertIn('id="deliverables"', source)
        self.assertIn("/deliverables`", source,
                      "the page must ask the listing route rather than assume the filenames")

    def test_the_page_names_no_deliverable_in_its_code(self):
        """A hardcoded name is the defect the listing route exists to prevent.

        Which documents exist is per workflow, so a name written into the page is either a dead link
        on most runs or a document silently never offered on the rest.

        **Comments are stripped first, and that is not a loophole.** The page explains why it asks
        rather than assumes, and explaining it means naming the documents — the first draft of this
        test read the whole file and failed on its own rationale. What must not contain a name is the
        code, so that is what is checked.
        """
        source = (Path(app_mod.__file__).parent / "templates" / "run.html").read_text(encoding="utf-8")
        code = "\n".join(line for line in source.splitlines()
                         if not line.lstrip().startswith(("//", "{#", "*", "<!--")))

        for name in app_mod.DELIVERABLE_NAMES:
            self.assertNotIn(name, code, f"the page hardcodes {name}; it should ask the listing")

    def test_a_rate_limit_is_not_reported_as_a_missing_file(self):
        """The regression: every non-200 read "that script is not on disk".

        A 429 is the one that made it wrong. Cloud Run rate-limits at the frontend, so the request
        never reaches the container and the file is sitting perfectly well on disk — a visitor was
        told it was missing, and a director went looking for an artifact nothing had deleted.
        """
        source = (Path(app_mod.__file__).parent / "templates" / "run.html").read_text(encoding="utf-8")

        self.assertNotIn("That script is not on disk", source)
        self.assertIn("function whyFailed(status)", source)
        self.assertIn("status === 429", source,
                      "a rate limit has to be distinguished from a missing file by name")
    # endregion

    def test_every_document_the_workflows_prescribe_is_on_the_list(self):
        """The list is closed, so a workflow naming a new document has to be added to it.

        Guarded here rather than trusted to the reading: these names come from
        `src/Polson.CLI/ProjectTemplate/*/instructions.md`, and a workflow that starts asking for a
        document nobody added would write it to disk and deliver it nowhere — which is exactly the
        gap this route was built to close.
        """
        templates = Path(__file__).resolve().parents[2] / "src" / "Polson.CLI" / "ProjectTemplate"
        if not templates.is_dir():
            self.skipTest("the CLI templates are not in this checkout")

        named = set()
        for instructions in templates.glob("*/*.md"):
            named.update(re.findall(r"`([a-zA-Z0-9_-]+\.(?:md|js))`",
                                    instructions.read_text(encoding="utf-8", errors="replace")))

        # Named by the instructions and not deliverables: the studio's own reference documents, and
        # the workflow file the agent is reading when it sees them.
        named -= {"GEMINI.md", "CLAUDE.md", "README.md", "Polson.core.md", "Polson.schema.md"}

        self.assertEqual(named - app_mod.DELIVERABLE_NAMES, set(),
                         "a workflow names a document the deliverables route will not serve")


class StreamTests(unittest.TestCase):
    """The record, as it is written, over SSE."""

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-stream-"))
        self.registry = Registry()
        self.client = TestClient(app_mod.create_app(self.root, self.registry))

        project = project_dir(self.root, "acme")
        self.broker = Broker()
        self.registry._runs["acme-1"] = Run(
            id="acme-1", project=_loaded(project), prompt="", stream=_StubStream(self.broker),
            started="2026-08-30T00:00:00+00:00", status="done")

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def test_a_watcher_gets_the_backlog_and_then_the_close(self):
        """Replay is what a refresh depends on: attaching late must still show the whole run."""
        self.broker.publish({"src": "server", "seq": 1, "type": "run.start"})
        self.broker.publish({"src": "server", "seq": 2, "type": "render",
                             "artifact": "artifacts/01.webp"})
        self.broker.close()

        with self.client.stream("GET", "/runs/acme-1/events") as response:
            self.assertEqual(response.status_code, 200)
            body = "".join(response.iter_text())

        self.assertIn("event: run.start", body)
        self.assertIn("event: render", body)
        self.assertIn("artifacts/01.webp", body)

        # And it says the run is over, so the page stops reconnecting.
        self.assertIn("event: run.closed", body)


class CurveScopeTests(unittest.TestCase):
    """The curve is a reading of *this run*, not of the project's whole history.

    A project's three event files are appended to across runs, exactly as `server.jsonl` is for the
    tailer. Reading them whole put an earlier run's work on this run's plot — and because the old
    points dominated the axes, the live ones arrived too small to see, so the curve looked frozen
    rather than wrong. That is the failure worth pinning: it is invisible on a project's first run
    and appears only on its second.
    """

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-curve-"))
        self.registry = Registry()
        self.client = TestClient(app_mod.create_app(self.root, self.registry))

        self.project = project_dir(self.root, "acme")
        events = self.project / "events"

        # Yesterday's run and today's, in the one file, as a real project accumulates them.
        lines = [
            _event("2026-08-30T09:00:00.000Z", 1, "stage.begin", stage="Yesterday"),
            _event("2026-08-30T09:00:01.000Z", 2, "note", stage="Yesterday", message="an old note"),
            _event("2026-08-31T15:00:00.000Z", 3, "stage.begin", stage="Today"),
            _event("2026-08-31T15:00:01.000Z", 4, "note", stage="Today", message="a new note"),
        ]
        (events / "server.jsonl").write_text("".join(lines), encoding="utf-8")

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def _register(self, since: str) -> None:
        self.registry._runs["acme-1"] = Run(
            id="acme-1", project=_loaded(self.project), prompt="", stream=None,
            started="2026-08-31T15:00:00+00:00", since=since, status="done")

    def test_only_this_runs_events_are_coded(self):
        self._register("2026-08-31T14:59:59.000Z")
        trace = self.client.get("/runs/acme-1/curve").json()["trace"]

        self.assertEqual([p["stage"] for p in trace], ["Today", "Today"])

    def test_the_earlier_run_is_not_merely_ordered_last(self):
        """Off-by-one on the cut would keep the old points and only move them."""
        self._register("2026-08-31T14:59:59.000Z")
        body = self.client.get("/runs/acme-1/curve").json()

        self.assertEqual(body["summary"]["actions"], 2)
        self.assertNotIn("an old note", [p["detail"] for p in body["trace"]])

    def test_without_a_cut_the_whole_project_is_read(self):
        """The fallback a caller with no run gets, and what the bug looked like."""
        self._register("")
        trace = self.client.get("/runs/acme-1/curve").json()["trace"]

        self.assertEqual([p["stage"] for p in trace], ["Yesterday", "Yesterday", "Today", "Today"])

    def test_the_first_point_is_relative_to_this_run_not_the_project(self):
        """The x-axis starts when the run did; otherwise a resumed run opens hours along it."""
        self._register("2026-08-31T14:59:59.000Z")
        trace = self.client.get("/runs/acme-1/curve").json()["trace"]

        self.assertEqual(trace[0]["t"], 0)
        self.assertEqual(trace[-1]["t"], 1000)


def _event(ts: str, seq: int, kind: str, **fields) -> str:
    return json.dumps({"ts": ts, "seq": seq, "src": "server", "type": kind, **fields}) + "\n"


class _StubStream:
    """A RunStream's surface, without the tailer or the agent behind it."""

    def __init__(self, broker: Broker) -> None:
        self.broker = broker

    def attach(self, *, replay: bool = True):
        return self.broker.attach(replay=replay)


def _loaded(project: Path):
    from orchestrator import project as project_mod
    return project_mod.load(project)


if __name__ == "__main__":
    unittest.main()


class ObserveOnlyPageTests(unittest.TestCase):
    """What the page offers where it can read a record but not drive one.

    **The fix this guards is about the page, not the routes.** Refusing a POST after the visitor has
    filled the form in is a refusal that arrives too late — and when the mounted studio first grew a
    boundary, a director filled in the brief form, submitted it, and got raw JSON on a black page.
    The routes were right and the page was still lying about what it could do.
    """

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-observe-only-"))
        project_dir(self.root, "acme", workflow="infographic")
        self.client = TestClient(app_mod.create_app(
            self.root, Registry(), observe_only=True, create_at="/new"))

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def page(self) -> str:
        response = self.client.get("/")
        self.assertEqual(200, response.status_code, response.text[:300])
        return response.text

    def test_the_brief_form_is_not_offered(self):
        self.assertNotIn('action="/projects"', self.page())

    def test_it_says_where_projects_are_made_instead(self):
        """Removing the form without saying where to go replaces one dead end with another."""
        self.assertIn('href="/new"', self.page())

    def test_starting_a_run_is_not_offered(self):
        self.assertNotIn('id="startbtn"', self.page())

    def test_watching_still_is(self):
        """The whole point of the mount. Reading is what this page is for."""
        page = self.page()
        self.assertIn('id="watchbtn"', page)
        self.assertIn("/observe", page)
        self.assertIn("acme", page)


class DrivingPageTests(unittest.TestCase):
    """The ordinary deployment, where the studio does drive — the paired half of the above.

    Without this, a change that hid the forms unconditionally would pass every test above and break
    the runtime the studio was built for.
    """

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="polson-driving-"))
        project_dir(self.root, "acme", workflow="infographic")
        self.client = TestClient(app_mod.create_app(self.root, Registry()))

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def test_the_brief_form_and_the_start_button_are_both_there(self):
        page = self.client.get("/").text
        self.assertIn('action="/projects"', page)
        self.assertIn('id="startbtn"', page)
