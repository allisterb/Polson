## The type: lesson

**A graphic a teacher puts in front of a class — projected, printed as a handout, or on the wall — that answers the
class's questions from the teacher's own material** in `documents/`: a syllabus section, a textbook chapter, lecture
notes, a worksheet. One panel per question, each **building the answer** from the material's own steps, terms and
figures, every line checked against the page it came from. A good one is what a teacher would make with a week and a
designer: exact, pictured, and saying nothing the material does not.

**Where this type and the instructions below disagree, this type wins**, and it changes three of them:

- **The material is the data, and it is more than numbers.** An infographic is an argument made from numbers; a lesson
  graphic is an explanation made from the material — its terms, steps, parts, causes, sequences and figures. The figure
  rules below still hold for every number; the material's *words* are checked too (*Every line confirmed*, below).
- **`Research` supplies nothing.** The teacher's material outranks the web, and a lesson that adds a true fact the
  teacher did not choose has still changed the lesson. Research is used only if the brief itself asks for something
  outside the material, and then as the instructions say.
- **Stage 1's goal block is the lesson's**: `CLAIM` is the questions answered; `READER` is who is learning; `PLACE` is
  where it is read (a projected slide, a handout on a desk, a classroom wall); `SUCCESS` is *a learner who has only this
  graphic can answer each question* — tested below with a cold reading.

**Audiences are optional**, as the instructions say: a bilingual class, or one lesson for two schools. The lesson is the
same in every version; only its language and written forms are the audience's.

### What the brief gives

The material, in `documents/`; the lesson, as the syllabus names it; who is learning; **the questions to answer**,
numbered, or none; whether the graphic gives the answers or leaves them for the class; how far it may go beyond the
material; whether the people and inventions it names are pictured; where it is shown; the sizes and formats. Fill the framing table in `brief.md` with these rows too:

| Parameter | Value |
| :--- | :--- |
| The material — each file, what it is, its pages | |
| The lesson, as the syllabus or the material names it | |
| Who is learning — their year or level, and what they already know | |
| The questions, numbered, in the teacher's words — or *proposed from the material* | |
| The answers — Give the answers, or Leave them for the class (*Give the answers* when unsaid) | |
| Beyond the material — Only the material, or Examples of our own, marked (*Only the material* when unsaid) | |
| People and inventions — Photographs, credited, or Named in type only (*Photographs, credited* when unsaid) | |
| Shown on — the room, or up close (*Classroom* when unsaid) | |

**At most five questions; three or four is a graphic a class can read.** With more, ask which. **With none**, propose
them from the material: its stated objectives, outcomes or review questions where it has them (quoted, with pages),
otherwise its main ideas turned into the questions a learner should answer. Record them as *proposed, not confirmed*
until the teacher says otherwise.

**A question may point at the material instead** — *"Exercises 10.4"*, *"the review questions on p. 214"*. Read the
exercises from the material (`Documents.find` the heading, then ask those pages), and remember that **being able to
answer an exercise set means knowing its methods, not seeing its answers**: group the exercises by the skill each needs,
make each skill a question (*"How do you …?"*, at most five), and build each skill's panel from the material's own worked
example for it. **No exercise is worked on the graphic**, whatever *The answers* says; their solutions, each worked in
the script, go in `teacher_notes.md` only. List every exercise under its skill there.

### Stage 1 — the reading: every question in one call

Read the material once, every question in one call with a schema, **at the top of `artwork.js`**, so every later run is
served from the cache:

```javascript
const MATERIAL = 'documents/<the main file>.pdf';
const ASK = 'This is a teacher\'s material for <the lesson>, taught to <who is learning>. Answer each question as THIS '
    + 'material teaches it. For each: the answer in one sentence in the material\'s own words, the sentence it rests on '
    + 'quoted exactly with its page, the steps, parts or reasons it gives on the way (each quoted with its page), every '
    + 'term it uses with the material\'s own definition and page, and every figure it prints for the answer exactly as '
    + 'printed with its unit. If the material does not answer a question, answerable false, and nothing invented.\n'
    + '1. <question one>\n2. <question two>\n3. <question three>';
const QUOTED = { type: 'object', required: ['text', 'quote', 'page'], properties: {
    text: { type: 'string' }, quote: { type: 'string' }, page: { type: 'integer' } } };
const SHAPE = { type: 'object', required: ['answers'], properties: { answers: { type: 'array', items: {
    type: 'object', required: ['n', 'answerable', 'answer', 'quote', 'page', 'steps', 'terms', 'figures'], properties: {
        n: { type: 'integer' }, answerable: { type: 'boolean' }, answer: { type: 'string' },
        quote: { type: 'string' }, page: { type: 'integer' },
        steps: { type: 'array', items: QUOTED },
        terms: { type: 'array', items: { type: 'object', required: ['term', 'definition', 'page'], properties: {
            term: { type: 'string' }, definition: { type: 'string' }, page: { type: 'integer' } } } },
        figures: { type: 'array', items: { type: 'object', required: ['label', 'printed', 'unit'], properties: {
            label: { type: 'string' }, printed: { type: 'string' }, unit: { type: 'string' } } } } } } } } };

const read = await Documents.ask(MATERIAL, ASK, { schema: SHAPE });
if (!read.success) { error(read.remedy); exit(read.failureName); }
if (read.warnings.length) for (const w of read.warnings) error('SCAN: ' + w);
const answers = read.answer.answers;
const numbersIn = s => (String(s).match(/\d[\d,]*(?:\.\d+)?/g) || []).map(n => n.replace(/,/g, ''));
const onPage = new Set(read.evidence.filter(e => e.found).flatMap(e => numbersIn(e.quote)));
for (const a of answers) for (const f of a.figures)
    f.found = numbersIn(f.printed).length > 0 && numbersIn(f.printed).every(n => onPage.has(n));
```

- **With no questions in the brief**, ask first for the material's own objectives or main ideas, with pages, and
  propose up to five from them.
- **A long document**: `Documents.find` each question's pages first (free), then `ask` with `{ pages, schema }`.
- **A figure not `found`, or anything in `read.fromImages`**, stays off the graphic until the teacher confirms it.
  Where `read.provenance.fallback` is set, every figure is unchecked: say so in `accuracy.md`.
- **A question the material does not answer gets a panel that says so**, in one plain sentence, never an answer from
  what you know.
- Record every figure in `brief.md`'s data table with the material and its page as the source.

### Every line confirmed by the material

**The page check sees only digits, and most of a lesson is words.** Once the panels' text is written and before Stage 5,
put **every line the graphic will carry** back to the material in one call — the same check the motion workflow's
lesson type runs, with the same three results recorded:

```javascript
// LINES: every line as it will be set, but an example of your own (marked own: true, see below).
const confirm = await Documents.ask(MATERIAL,
    'For each line, say whether this material supports it with exactly that meaning. Watch the scope and words such as '
    + '"always", "all", "only", "never". Quote the material\'s sentence with its page; where the line says more or less, '
    + 'give the material\'s own wording. List the words in the quoted sentence that limit or soften it ("usually", '
    + '"most", "can", "may"), or none. Say whether the line uses a term the material does not, and give its term.\n'
    + LINES.map((l, i) => `${i + 1}. ${l}`).join('\n'),
    { schema: { type: 'object', required: ['lines'], properties: { lines: { type: 'array', items: { type: 'object',
        required: ['n', 'supported', 'quote', 'page', 'materialWording', 'qualifiers', 'termsNotInMaterial'],
        properties: { n: { type: 'integer' }, supported: { type: 'boolean' }, quote: { type: 'string' },
            page: { type: 'integer' }, materialWording: { type: 'string' },
            qualifiers: { type: 'array', items: { type: 'string' } },
            termsNotInMaterial: { type: 'array', items: { type: 'string' } } } } } } } });
if (!confirm.success) { error(confirm.remedy); exit(confirm.failureName); }
const unsupported = confirm.answer.lines.filter(l => !l.supported);
Stage.check('every line is the material\'s', unsupported.length === 0,
    unsupported.map(u => `"${LINES[u.n - 1]}" -> "${u.materialWording}"`).join('; ') || 'all confirmed');
const offTerm = confirm.answer.lines.filter(l => l.termsNotInMaterial.length);
Stage.check('every term is the material\'s', offTerm.length === 0,
    offTerm.map(l => `"${LINES[l.n - 1]}" uses ${l.termsNotInMaterial.join(', ')}`).join('; ') || 'all the material\'s');
const dropped = confirm.answer.lines.filter(l => l.supported && (l.qualifiers || [])
    .some(q => !LINES[l.n - 1].toLowerCase().includes(q.toLowerCase())));
Stage.check('no line drops its sentence\'s qualifiers', dropped.length === 0,
    dropped.map(l => `"${LINES[l.n - 1]}" (the material: "${l.quote}")`).join('; ') || 'none dropped');
```

An unsupported line is rewritten in the material's wording and the list asked again; a term the material does not use is
replaced by its term everywhere. The quotes go in `teacher_notes.md`, beside each line.

### The rules of a lesson

- **The material is the authority, including its words**: its terms, notation, units, spelling, definitions and
  methods. Where a method you know differs from the one it teaches, the material's is shown and yours is not mentioned.
- **Nothing from memory**: no fact, date, name, figure, quotation or anecdote the material does not contain.
- **Decoration carries no facts.** Set dressing is shapes, texture and the material's own words — never an invented
  name, date, number, signature, reference number, institution or stamp, and never a claim about the graphic itself
  (*"verified"*, *"cross-checked"*) that is typed rather than computed. A blueprint from this studio carried a drawing
  number, a contract number, sign-off names and an *"all figures cross-checked"* stamp as set dressing; on a classroom
  wall a learner copies it into their notes as fact. **The blueprint, specimen and editorial languages invite exactly
  this chrome**: in a lesson, every title-block field, catalogue number and folio is either the material's (paged) or
  left empty.
- **If the material looks wrong, tell the teacher; do not correct it.** The point goes into `teacher_notes.md` with its
  quote and page, and stays off the graphic until the teacher answers.
- **Simplify without making it false**: qualifiers and scope stay, as the check above enforces.
- **Define each term the first time it appears**, in the material's definition.
- **A real person is pictured only by a photograph**: one the teacher supplies in `documents/`, or one `Photo.of`
  delivers under *People and inventions*, below. Never a generated, drawn or traced likeness; without a photograph, a
  person appears in type, by name and role as the material gives them.
- **Colour never carries meaning alone**: a colour that codes something is paired with a label, a shape or a position,
  and a concept keeps its colour across every panel. Contrast 4.5 : 1 for text.

### Beyond the material

The brief's `- Beyond the material:` line, **Only the material** when it has none. **Only the material**: every example
is the material's, paged. **Examples of our own, marked**: an example of a method or idea the material teaches — new
numbers in a worked sum, a second case of a rule — labelled **Example** on the graphic, its figures computed in the script
and passed to the read-back as `computed`; never a new fact about the world.

### People and inventions — photographs, credited

The brief's `- People and inventions:` line, **Photographs, credited** when it has none. **Named in type only**: no
photographs; each appears by name, as the material gives it.

**Photographs, credited**: a person, invention, machine or artefact **the material names**, where it carries a panel —
the person a rule or method is named after, the invention a chapter is about — may be shown in a photograph from
Wikimedia Commons through `Photo.of`, which refuses an ambiguous name, a subject whose description lacks the word you
expect, and a file with no stated licence. **Named things, never concepts**: what the lesson teaches (a Venn diagram, a
cell) is drawn from the material, as every panel is; a Commons picture of a concept carries labels nobody checked. Ask
for the thing by the material's name for it (*Difference engine*, not *calculator*): a general name brings back a modern
example. Never decoration, and never someone the material does not mention.

```javascript
// Each person or invention the material names: its name as the material gives it, its word for what it is, its page.
const PICTURED = [{ name: 'John Venn', expect: 'logician', page: 3 }];
const photos = {};
for (const p of PICTURED) {
    const photo = await Photo.of(p.name, { expect: p.expect, width: 960,
        requireLicence: ['Public domain', 'CC0', 'CC BY', 'CC BY-SA'] });
    if (!photo.success) { log(`${p.name}: ${photo.failureName}, named in type instead. ${photo.remedy}`); continue; }
    const whole = /SA/.test(photo.licence.name);         // share-alike: shown whole, never tinted or cropped
    log(`${p.name}: "${photo.subject.description}", ${photo.licence.name}${whole ? ', shown whole' : ''}, ${photo.creditLine()}`);
    photos[p.name] = { photo, whole };
}

// The archival treatment, for a public-domain, CC0 or CC BY photograph: greyscale, tinted to the graphic's ink.
function archival(photo, w, h, ink) {
    const c = createCanvas(w, h), ctx = c.getContext('2d');
    const s = Math.max(w / photo.width, h / photo.height);      // cover the frame, cropped from the top: a face sits high
    ctx.filter = 'grayscale(1) contrast(110%)';
    ctx.drawImage(Skia.Image.fromDataUrl(photo.toDataUri()), (w - photo.width * s) / 2, 0, photo.width * s, photo.height * s);
    ctx.filter = 'none';
    ctx.globalCompositeOperation = 'color'; ctx.fillStyle = ink; ctx.fillRect(0, 0, w, h);
    return c;                                                   // paper.image(archival(...), x, y, w, h)
}
```

- **A refusal is final**: the picture is left out and the name is set in type. Never retry under a looser name, another
  `expect` or a relaxed licence until something comes back.
- **Check identity against the material**: read each `subject.description` beside what the material says; a role or a
  period that disagrees is a different subject. **Look at every photograph before it is placed**: a lead image can be a
  statue, a signature, a building named after them, or a replica.
- **The caption is the material's**: the name as it gives it, and a role or dates only where it gives them. Dates from
  the photograph's description are not the material's and stay off.
- **Share-alike photographs are shown whole**, fitted inside a frame with the ground showing around them, never tinted,
  cropped or cut out: changing one would put its licence on what we made of it.
- **The same photograph in every size**, sized to its panel: on a phone screen it shares the column with the panel's
  words and never pushes them to a second screen.
- **Credits**: every line of `Photo.credits()` on the graphic, each its own text, exactly as returned, at the foot of
  each size, at that size's floor (on the slide, mark them `data-print-exempt="legibility"` with the source line). The
  read-back knows each as the photograph's credit; a credit retyped or merged into one line comes back unsourced.
  Lettering inside a photograph (a museum placard) reads as a stray: look at it, then
  `Verify.stray(name, n, 'pictured', 'the placard in the photograph of …')`.
- **For the teacher to check**: each photograph, its description, licence and `photo.sourceUrl`, in `teacher_notes.md`.

### Mathematics in the material — every result computed, never read

A PDF's text layer scrambles notation (`A ∩ B` reads as *"A B ∩"*, ¾ as *"3 4"*), and the line check reads the same
text, so it cannot catch a misreading. For any mathematics:

- **Compute every result in the script** from what the material gives — a set operation with real sets
  (`[...A].filter(x => B.has(x))`), a sum, a count, a region of a Venn diagram — and draw what the script computed.
  The material's printed result must agree; where it does not, both go to `teacher_notes.md` and neither is drawn.
- **Check every derivation the graphic shows** with `Verify.derivation([...steps], { name })`, its steps as LaTeX
  strings, and a stated rule with `Verify.claim`. Both record their own verdicts.
- **Use the material's notation** (`A′` or `Aᶜ`, `⊂` or `⊆`) and say in `teacher_notes.md` how each symbol was read.
- **A diagram's contents are a reading of a picture** and stay off until the teacher confirms them; where the text
  states the same facts, build the diagram from the text.

### The answers

The brief's `- The answers:` line, **Give the answers** when it has none.

- **Give the answers**: each panel ends on its answer, the material's sentence, set as the panel's largest text after
  the question, with a footnote source line (*"Ch. 4, p. 41"*).
- **Leave them for the class**: each panel lays out the material's steps, parts and terms the answer needs, and ends on
  the question with **an empty answer space** — ruled lines on a handout, a blank box on a projected slide. The answers
  are in `teacher_notes.md` only, never on the graphic. This is a worksheet: say so in the title (*"…: can you
  answer these?"*).

### Forms for a lesson

Stage 2's rule holds — one form per question, and at least three different forms where the questions differ — and the
forms are the teacher's, not only the chart's: **a labelled diagram** (parts named on the parts, never in a legend),
**a process** (numbered steps with arrows), **a cycle**, **a timeline**, **a comparison** (side by side, the same
attributes in the same order), **a worked example** set out line by line as the material sets it, **a cause and its
effects**, **a hierarchy** (a word into its parts, a classification, a family: `Layout.tree` places the boxes and
gives the connectors, and says when it does not fit), and the charts of Manual 13 for the material's figures. Each panel
reads question → build → answer (or answer space), top to bottom or left to right, in the same order in every panel.

### Every size has a smallest type

**The read-back does not check size.** It reads pixels, not paper or a phone: it read 13 px type on a 300-dpi Letter
page, which prints at 3 pt. So each size has a floor, the smallest type any line on it may be set at, in that size's own
pixels, and body text sits well above it:

| Size | Smallest type, any line | Body, steps and answers | Why |
| :--- | :--- | :--- | :--- |
| Phone screens, 1080 × 1920 | 34 px | 44 px or more | a phone shows 1080 px about 390 points wide: 12 pt and 16 pt as read |
| A4 or Letter handout, 300 dpi | 38 px | 46 px or more | 9 pt and 11 pt on paper |
| Projected, 1920 × 1080 | the room rule below | | |

**The studio measures it, not you.** `Verify.legibility(paper, { name })` (or a canvas) knows each size by its pixels,
measures every line on the page, and records its own check; `Verify.image` runs it again with every read-back in a lesson
project. `Stage.check` refuses a size or back-row claim of your own. Call it on each size as soon as its panels are laid
out, before the read-back:

```javascript
const legible = Verify.legibility(paper, { name: 'final_phone_1' });   // the floor for a 1080 × 1920 screen
log(legible.summary);
for (const s of legible.small) log(`${s.size} px  ${s.text}`);         // `size` on a phone or a page, `cap` on a slide
```

A size that cannot hold its words at its floor is carrying too many: the phone splits a panel across two screens, the
handout drops what the material leaves to the teacher (it goes in `teacher_notes.md`), never the type size.

### Where it is projected — the back row must read it

The brief's `- Shown on:` line, which applies to the projected size only. **Up close** needs no distance check: the
floors above cover it. **A room** does: every
line the class must read — questions, answers, terms, labels — at least the capital height of the **2010 ADA Standards,
Table 703.5.5** (US Department of Justice; public domain): **16 mm up to 1830 mm away, plus 3.2 mm for each 305 mm
beyond**. It is a sign rule, cited as the best public rule of thumb for size, not as compliance; say so in
`accuracy.md`.

`Verify.legibility(paper)` on the 1920 × 1080 slide holds every line to it, in capital height: an "H" of the line's own
face at its size, so a face with short capitals needs a larger size. The footnote source line is the teacher's: mark it
`data-print-exempt="legibility"` (`paper.text(…).attr({ 'data-print-exempt': 'legibility' })`) and it is listed as exempt
rather than measured. Nothing else may be exempt.

**It asks for large type**, about 60 px of capital height at 1080p in a classroom: a projected panel holds a few words
and a picture, and the handout and the phone screens carry the rest.

### The cold reading — the success test

Once the final is rendered, a separate reading answers the questions **from the graphic alone**:

```javascript
// A final's render in artifacts/ (`Verify.image` saves one as artifacts/verify/<name>.png); the brief's questions as given.
const cold = await Documents.ask('artifacts/verify/final_a4.png',
    'Using only what this graphic shows, answer each question in one sentence. If it does not show the answer, say so.\n'
    + QUESTIONS.map((q, i) => `${i + 1}. ${q}`).join('\n'));
log(cold.success ? cold.text : cold.remedy);
```

Compare each answer with the material's yourself and record `Stage.check('a learner can answer each question from the
graphic alone', …, '<which, and which not>')`. Under *Leave them for the class*, the reading should find the steps and
terms but **not** the answers: a graphic that gives them away has failed the worksheet. A model is standing in for a
learner, and `accuracy.md` says so.

### teacher_notes.md — written for the teacher, delivered with the graphic

At the project root, in plain words, the graphic's companion and answer key: the lesson, the material and pages used;
**one section per question** — the question, **the answer in the material's words with its quote and page**, the panel
that carries it, its terms with their pages, any example of our own; **for the teacher to check** — every point that
looked wrong (quoted, paged, left off), every unanswered question, every unconfirmed reading of a diagram, every
photograph with its description, licence and source, and every name left in type with why; and **what the graphic
leaves out**, one line each with its page.

### Deliverables, for a lesson

One version per size the brief names, all from one design and one script, with the same panels in the same order:

- **Phone screens** (1080 × 1920): what most students read, so the version a class actually uses. **A cover and one
  screen per question**, each the panel's question, its build and its answer in one column, read top to bottom without
  zooming: `artifacts/final_phone_0.png` (the cover: the lesson, and the questions listed), then `final_phone_1.png` …
  one per question, in order. A panel too long for one screen at its floor continues on the next
  (`final_phone_2b.png`), never smaller. PNG or WebP, no PDF: a phone opens pictures.
- **A handout** (A4 or Letter): the fuller version, every panel on one page, with its print PDF from the same paper
  (`outPdf` with `pdfSize: 'A4'` or `'Letter'`). The PDF is vector, so print resolution does not make it heavier.
- **Projected** (1920 × 1080): sparse and large, by the room rule.

Name each by its size — `final_phone_1.png`, `final_a4.svg`, `final_projector.svg` — with its render beside it.
`teacher_notes.md` beside them. **`Verify.image` reads every file delivered, each under its own `name`** (one call per
phone screen), and the server fails any `final` written by a script that read no still of its size. The cold reading
reads the handout if there is one (every panel on one image), otherwise each phone screen with its own question, otherwise
the projected one.

### The look

{{FILING}}

**When no design language follows here, the director left it to you.** Choose one of the studio's five — blueprint,
brutalist, editorial, specimen, swiss — or a plain one that suits the subject and the learners, and record why with an
`INFERRED:` line. For younger learners, the plainest that still has a point of view.
