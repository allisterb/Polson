## The type: lesson

**A narrated motion film a teacher shows a class: it answers the class's questions from the teacher's own material** — a
syllabus section, a textbook chapter, lecture notes, a worksheet — in `documents/`. Two minutes by default. Every claim
it makes is the material's, in the material's terms, checked against the page it came from; the questions are what the
learners should be able to answer afterwards, so the film **builds each answer** rather than announcing it. A good one is
what a teacher would make with a week and a designer: short, exact, pictured, and saying nothing the material does not.

Where this type and the instructions above disagree, this type wins: there is no poster to carry over and no film to
look up. The subject is the material. **Audiences are optional.** With none, make one film for the class the brief
describes; with `Audience A`, `Audience B`… lines, one film per audience as the instructions' *More than one audience*
says: a bilingual class, or one lesson taught in two schools. The lesson is the same in every film, read once from the
material; only its language and its written forms are the audience's.

**What this is not.** It is not a report explainer (`report`, figures from a filing for investors) and not a pitch. A
lesson's material is the teacher's authority, not evidence to be weighed: it is followed, not argued with.

### What the brief gives

The material, in `documents/` (find it with `Documents.list()`); the lesson, as the syllabus names it; who is learning;
**the questions to answer**, numbered, or none; whether the film gives the answers or leaves them for the class; how far
it may go beyond the material; whether the people and inventions it names are pictured; the look; where it is shown; the
length; narration. Fill the brief table in `brief.md`
with these rows in place of the film ones, and ask for what is missing:

| Parameter | Value |
| :--- | :--- |
| The material — each file, what it is (chapter, notes, slides), its pages | |
| The lesson, as the syllabus or the material names it | |
| Who is learning — their year or level, and what they already know | |
| The questions, numbered, in the teacher's words — or *proposed from the material* | |
| The answers — Give the answers, or Leave them for the class (*Give the answers* when unsaid) | |
| Beyond the material — Only the material, or Examples of our own, marked (*Only the material* when unsaid) | |
| People and inventions — Photographs, credited, or Named in type only (*Photographs, credited* when unsaid) | |
| Look — Our own design, or Match the material's look (*Our own design* when unsaid) | |
| Shown on — the room, or a screen up close (*Classroom* when unsaid) | |
| Length (two minutes by default) and narration (Enabled, or Disabled) | |
| Anything explicitly ruled out | |

**At most five questions.** Each needs twenty to thirty-five seconds to be built and answered; more makes a film no class
sits through in one go. With more, ask the teacher which five. **With none**, propose them from the material in Q1: its
own stated objectives, outcomes or review questions where it has them (quoted, with their pages), otherwise the main
ideas it develops, each turned into the question a learner should be able to answer. Never proceed on questions you
supplied as though the teacher had chosen them; with no answer, record them in `direction.md` as *proposed, not
confirmed*.

### Questions that point at the material — an exercise set

**A question may name part of the material instead of asking**: *"Exercises 10.4"*, *"the review questions on p. 214"*,
*"so they can do the exercise set"*. Read it from the material: `Documents.find` its heading, then ask those pages for
each exercise, quoted with its page and its parts.

**Being able to answer an exercise set means knowing the methods it uses, not having seen its answers.** So:

1. **Group the exercises by the skill each needs** — *find an intersection from two lists*, *shade the region an
   expression names*, *name a shaded region*, *find a missing count* — and make each skill one of the film's questions,
   asked as *"How do you …?"*, in the material's words. At most five, as above; with more skills than that, Q1 asks which.
2. **Teach each skill through the material's own worked example** for it — the section's *Example*, its *Solution*,
   step by step as the material sets it out — or, under *Examples of our own, marked*, a new one, labelled.
3. **Never work an exercise on screen or in the voice**, whatever *The answers* says: *Give the answers* answers the
   skill questions, and the exercises stay the students' to do.
4. **The exercises' solutions go in `teacher_notes.md` only**, each worked in the script (*Mathematics in the
   material*, below), never copied from a reading — the material may print no answers, and a reading of one is still a
   reading.

Q1 lists every exercise under the skill it needs, so the teacher can see that the skills cover the set; an exercise no
skill covers is named there, with why.

### Stage 1 — the reading: every question in one call

`Documents.ask` reads a PDF page by page and returns **evidence**: the page and the exact words or figures each answer
used, each looked for on its page by the engine. Ask every question in one call, with a schema, **at the top of
`motion.js`**: the same question of the same document is served from the cache for nothing, so every later run asks
again rather than copying the material by hand.

```javascript
const MATERIAL = 'documents/<the main file>.pdf';
const ASK = 'This is a teacher\'s material for <the lesson>, taught to <who is learning>. Answer each question as THIS '
    + 'material teaches it, not as another source would. For each: the answer in one sentence in the material\'s own '
    + 'words, the sentence it rests on quoted exactly with its page, the steps or reasons the material gives on the way '
    + 'to it (each quoted with its page), every term it uses for the answer with the material\'s own definition and '
    + 'page, any worked example it gives (quoted, with its page), and every figure it prints for the answer exactly as '
    + 'printed with its unit. If the material does not answer a question, say so: answerable false, and nothing invented.\n'
    + '1. <question one>\n2. <question two>\n3. <question three>';
const QUOTED = { type: 'object', required: ['text', 'quote', 'page'], properties: {
    text: { type: 'string' }, quote: { type: 'string' }, page: { type: 'integer' } } };
const SHAPE = { type: 'object', required: ['answers'], properties: { answers: { type: 'array', items: {
    type: 'object', required: ['n', 'answerable', 'answer', 'quote', 'page', 'steps', 'terms', 'figures'], properties: {
        n: { type: 'integer' }, answerable: { type: 'boolean' },
        answer: { type: 'string', description: 'the answer in one sentence, in the material\'s words' },
        quote: { type: 'string' }, page: { type: 'integer' },
        steps: { type: 'array', items: QUOTED },
        terms: { type: 'array', items: { type: 'object', required: ['term', 'definition', 'page'], properties: {
            term: { type: 'string' }, definition: { type: 'string' }, page: { type: 'integer' } } } },
        example: QUOTED,
        figures: { type: 'array', items: { type: 'object', required: ['label', 'printed', 'unit'], properties: {
            label: { type: 'string' }, printed: { type: 'string' }, unit: { type: 'string' } } } } } } } } };

const read = await Documents.ask(MATERIAL, ASK, { schema: SHAPE });
// 'Pending': the read outlived this script and is finishing into the cache. Run the script again, unchanged.
if (!read.success) { error(read.remedy); exit(read.failureName); }
if (read.warnings.length) for (const w of read.warnings) error('SCAN: ' + w);
const answers = read.answer.answers;

// A figure is usable when every number in it, as printed, is in a quote the engine found on its page.
const numbersIn = s => (String(s).match(/\d[\d,]*(?:\.\d+)?/g) || []).map(n => n.replace(/,/g, ''));
const onPage = new Set(read.evidence.filter(e => e.found).flatMap(e => numbersIn(e.quote)));
for (const a of answers) for (const f of a.figures)
    f.found = numbersIn(f.printed).length > 0 && numbersIn(f.printed).every(n => onPage.has(n));
log(`${read.provenance.model} via ${read.provenance.route}, ${read.provenance.pages} pages; unverified: ${JSON.stringify(read.unverified)}`);
```

- **With no questions in the brief**, ask first for the material's own: *"What does this material say a learner should
  be able to do or answer? List its stated objectives, outcomes and review questions, quoted, with their pages. If it
  states none, list the main ideas it develops, one line each, with their pages."* Propose up to five from that in Q1,
  then ask them as above.
- **A long document**: `Documents.find` the pages each question sits under first (free, exact), then `ask` those pages
  with `{ pages: '41-42', schema: SHAPE }`, one call per question.
- **A figure not `found`, or anything in `read.fromImages`** (a reading of a diagram or a photo page), stays off the
  screen until the teacher confirms it in Q1. Where `read.provenance.fallback` is set, `read.evidence` is empty and
  **every figure is unchecked**: say so in `direction.md` and in Q1.
- **A question the material does not answer gets a scene that says so**, in one plain sentence (*"This chapter does not
  say why; ask your teacher."*), and Q1 tells the teacher. It is never answered from what you know.
- **Record it**: `Stage.check('every answer is the material\'s', …, 'N answered, M not in the material')`.

### Stage 1b — every line confirmed by the material

**A sentence's words are a claim too, and the page check sees only digits.** Once the scenes and the voice are written and
before anything is designed, put **every line the film will show or say** back to the material in one call. A line marked
`own` is an example of your own (*Beyond the material*, below): it is not put to the material, and it is labelled so on
screen.

```javascript
const LINES = SCENES.flatMap(s => s.lines.filter(l => !l.own).map(l => l.shown));   // as they will be set and said
const confirm = await Documents.ask(MATERIAL,
    'For each line, say whether this material supports it with exactly that meaning. Watch the scope: who or what it '
    + 'covers, when, and words such as "always", "all", "only", "never", "every". Quote the material\'s sentence, and '
    + 'where the line says more or less than the material, give the material\'s own wording. List the words in the '
    + 'quoted sentence that limit or soften it, exactly as written ("usually", "most", "can", "may", "in this course"), '
    + 'or none. Say whether the line uses a term the material does not, and give the material\'s term.\n'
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
// A qualifier in the quote, missing from the line, widens it: "most plants" taught as "plants".
const HEDGES = /\busually\b|\bmost\b|\bmay\b|\bmight\b|\bcan\b|\btypically\b|\boften\b|\bgenerally\b|in this course/gi;
const dropped = confirm.answer.lines.filter(l => l.supported).flatMap(l => {
    const shown = LINES[l.n - 1].toLowerCase();
    const words = [...new Set([...(l.qualifiers || []), ...((l.quote || '').match(HEDGES) || [])]
        .map(w => w.toLowerCase().trim()).filter(Boolean))];
    const missing = words.filter(w => !shown.includes(w));
    return missing.length ? [`"${LINES[l.n - 1]}" drops "${missing.join('", "')}" (the material: "${l.quote}")`] : [];
});
Stage.check('no line drops its sentence\'s qualifiers', dropped.length === 0, dropped.join('; ') || 'none dropped');
```

- **An unsupported line is rewritten in the material's wording**, and the whole list asked again: a fix is a new claim.
- **A term the material does not use is replaced by the material's**, everywhere: if the chapter says *gradient*, the
  film never says *slope*, and the voice says it the same way. A class taught one word and shown another learns two.
- **Put the quotes in `teacher_notes.md`** beside each line: the line, the material's sentence, and the page.

### The rules of a lesson

- **The material is the authority, including its words.** Its terms, notation, units, spelling, definitions and
  methods are the film's. Where the method you know differs from the one it teaches (a different way to set out long
  division, a different convention for a sign), **the material's is the one shown**; yours is not mentioned.
- **Nothing from memory.** No fact, date, name, figure, quotation, anecdote or "fun fact" the material does not contain,
  however well you know it and however true it is. A lesson that adds a true fact the teacher did not choose has still
  changed the lesson.
- **Decoration carries no facts.** Set dressing is shapes, texture and the material's own words. Never an invented name,
  date, number, signature, label, reference number, institution, quotation or stamp — and never a claim about the film
  itself (*"verified"*, *"accurate"*, *"cross-checked"*) typed rather than computed. An Apollo blueprint from this studio
  carried a drawing number, a contract number, sign-off names and an *"all figures cross-checked"* stamp as set dressing;
  on a classroom screen a learner copies set dressing into their notes as fact.
- **If the material looks wrong, say so to the teacher; do not correct it.** A point that seems mistaken or out of date
  goes to Q1 with its quote and page, and into `teacher_notes.md`. Until the teacher answers, it stays **off the
  screen**: the film neither repeats it nor silently fixes it.
- **Simplify without making it false.** A qualifier stays (*"most"*, *"in this model"*), a scope stays (*"in this
  course we assume…"*), and a simplification the material itself makes is shown as it makes it. Stage 1b checks it.
- **Define each term the first time it appears**, in the material's definition, on screen as well as in the voice.
- **Words at the learners' level**, as the brief describes them: short sentences, the material's vocabulary, no jargon
  it has not introduced.
- **A real person is pictured only by a photograph**: one the teacher supplies in `documents/`, or one `Photo.of`
  delivers under *People and inventions*, below. Never a generated, drawn or traced likeness, and never an image URL of
  your own; without a photograph, a person appears in type, by name and role as the material gives them.
- **Colour never carries meaning alone.** Some learners cannot tell red from green: every colour that codes something is
  paired with a label, a shape or a position, and a concept keeps its colour for the whole film. Contrast 4.5 : 1 for
  text.
- **No adjectives on the content** — not "amazing", "incredible", "simple", "easy". A learner who finds the easy part
  hard is told by the film that they are slow.

### Beyond the material — examples of our own

The brief's `- Beyond the material:` line, **Only the material** when it has none.

- **Only the material**: every example is the material's own, quoted and paged. With none in the material, a scene uses
  the material's own case or its general statement, not one you make up.
- **Examples of our own, marked**: you may add **an example of a method or idea the material teaches** — new numbers in
  a worked sum, a second case of a rule it states — and nothing else. It is labelled **Example** on screen, its every
  figure is computed in the script (passed to the read-back as `computed`, with its working), and it is marked `own` in
  `SCENES`. It never states a new fact about the world: no statistic, date, place, person or event. Q1 lists every one.

### People and inventions — photographs, credited

The brief's `- People and inventions:` line, **Photographs, credited** when it has none. **Named in type only**: no
photographs; each appears by name, as the material gives it.

**Photographs, credited**: a person, invention, machine or artefact **the material names** may be shown in a
photograph from Wikimedia Commons, through `Photo.of`, which refuses an ambiguous name, a subject whose description lacks
the word you expect, and a file with no stated licence. What may be pictured:

- **Only what the material names, where it carries a scene**: the person a rule or a method is named after, the
  invention a chapter is about. Never decoration, and never someone the material does not mention, however famous.
- **Named things, never concepts.** What the lesson teaches (a Venn diagram, a cell, the water cycle) is drawn from the
  material, as every scene is: a Commons picture of a concept carries labels and claims nobody checked, often in another
  language. Ask for the thing by the material's name for it (*Difference engine*, not *calculator*): a general name
  brings back a modern example, and *Telephone* returns a 2012 handset.

Fetch them in one script, with the material's own word for what each is:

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

// The archival treatment, for a public-domain, CC0 or CC BY photograph: greyscale, tinted to the film's ink.
function archival(photo, w, h, ink) {
    const c = createCanvas(w, h), ctx = c.getContext('2d');
    const s = Math.max(w / photo.width, h / photo.height);      // cover the frame, cropped from the top: a face sits high
    ctx.filter = 'grayscale(1) contrast(110%)';
    ctx.drawImage(Skia.Image.fromDataUrl(photo.toDataUri()), (w - photo.width * s) / 2, 0, photo.width * s, photo.height * s);
    ctx.filter = 'none';
    ctx.globalCompositeOperation = 'color'; ctx.fillStyle = ink; ctx.fillRect(0, 0, w, h);
    return c;                                                   // comp.image({ image: archival(...), tl, br })
}
```

- **A refusal is final**: the picture is left out and the name is set in type. Never retry under a looser name, a
  different `expect` or a relaxed licence until something comes back: that is how a stranger's face gets a caption.
- **Check identity against the material**: read each `subject.description` beside what the material says. A role or a
  period that disagrees is a different subject, however right the picture looks. **Look at every photograph before it
  is placed**: a lead image can be a statue, a signature, a building named after them, or a modern replica.
- **The caption is the material's**: the name as it gives it, and a role or dates only where it gives them. Dates from
  the photograph's description are not the material's and stay off the screen.
- **Share-alike photographs are shown whole**, fitted inside a frame with the paper showing around them, never tinted,
  cropped or cut out: changing one would put its licence on what we made of it.
- **In the film**: one photograph held per scene, framed on the paper, with at most one slow push-in (5% over the scene)
  and never while its caption is being read. Never animated, never cut out of its background, never placed in a scene
  as though the person were there.
- **Credits**: every line of `Photo.credits()` on the end card, each its own text with `desc: 'small print'`, exactly as
  returned. The read-back knows each one as the photograph's credit; a credit retyped or merged into one line comes back
  unsourced. The same lines go in `teacher_notes.md`. Lettering inside a photograph (a museum placard) reads as a
  stray: look at its frame, then `Verify.stray(n, 'pictured', 'the placard in the photograph of …')`.
- **The teacher confirms them in Q1**: each photograph, its description and its licence. Without an answer it is used,
  and listed in `teacher_notes.md` under *For the teacher to check*.

### Mathematics in the material — every result computed, never read

**A reading of mathematics is the weakest reading there is.** A PDF's text layer scrambles notation — `A ∩ B` comes out
as *"A B ∩"*, ¾ as *"3 4"*, a set's braces apart from its members, a matrix as a column of loose letters — and the
Stage 1b check reads the same scrambled text, so it cannot catch a misreading. An equation drawn as a picture is a
reading of a picture. So for any mathematics, a lesson's figures and answers are **worked, not copied**:

- **Compute every result in the script** from what the material gives: a set operation with real sets
  (`const A = new Set([1, 2, 3, 4]), B = new Set([4, 5]); const AnB = [...A].filter(x => B.has(x));`), a sum, a count,
  a region of a Venn diagram, a solved equation. The screen shows what the script computed. **The material's printed
  result must agree with it**; where it does not, the reading or the material is wrong, and it goes to Q1 with both.
- **Set every equation and expression with `comp.equation({ latex, … })`**, never lettered as text, so the read-back
  reads it through the parser and `1/3` and `\frac{1}{3}` are one reading.
- **Check every derivation the film shows** — a worked solution line by line (`156 = 236 − 2x`, then `2x = 80`, then
  `x = 40`) — with `Verify.derivation([...steps], { name })`, and a stated rule (*"n(A ∪ B) = n(A) + n(B) − n(A ∩
  B)"*) with `Verify.claim`. Both record their own verdicts; do not write one.
- **Show the material's notation**: its symbols (`A′` or `Aᶜ`, `⊂` or `⊆`), its layout of a working, its order of
  steps. Show the teacher in Q1 how each symbol was read, so a misreading of the notation is caught before anything is
  drawn.
- **A diagram's contents are a reading of a picture** — which number sits in which region of a Venn diagram, a tick
  in a logic table — and stay off the screen until the teacher confirms them, as *Stage 1* says. Where the text states
  the same facts (*"8 students play football and cricket"*), build the diagram from the text, and compute the rest.

### Look — our own design, or the material's

The brief's `- Look:` line, **Our own design** when it has none.

- **Our own design**: one family, one accent on a neutral, and a colour for each recurring concept, chosen with the
  concepts and recorded with reasons.
- **Match the material's look**: in a `Documents.ask` of its own, after the content read, ask for the material's ground
  and text colours, its accent and what it marks, its typefaces (kind, weight, case) and its recurring devices
  (numbering, boxes, icons), with the pages each is seen on. **A colour from that answer is a reading of a picture**: show
  the swatches in Q1 for the teacher to confirm, and say so in `direction.md`. Set the type in an installed face of the
  same kind, named as a match, never as the material's own font. Its layouts are not traced; the scenes are still
  pictures built for a film.

### Where it is shown — the back row must read it

The brief's `- Shown on:` line, the **Classroom** preset when it has none. A screen up close (a laptop, a tablet) needs no
check below; a room does. **Every line the class must read** — the question, the answer, a term and its definition, a
label on a diagram — must be legible from the back row. The source line and the end card's small print are for the
teacher and are exempt.

The rule is the one the store sign uses: the **2010 ADA Standards, Table 703.5.5** (US Department of Justice; public
domain) — **at least 16 mm of capital height up to 1830 mm (6 ft) away, plus 3.2 mm for each 305 mm (1 ft) beyond**. It
is a rule for signs, cited here as the best public rule of thumb for size, not as compliance: say exactly that in
`direction.md`.

**The studio measures it, not you.** `Verify.legibility(comp)` reads the room from the brief, measures every text the film
shows on the frame — its capital height at the largest it is held, group scales and the camera counted — and records its
own check; `Verify.film` runs it again at delivery. The source line and the end card's small print are exempt when their
`desc` begins `'source'` or `'small print'`. `Stage.check` refuses a back-row claim of your own.

```javascript
// Once the scenes are built, before any key is polished: the rule, and every line under it.
const legible = Verify.legibility(comp);
log(legible.summary);                       // e.g. "3 of 41 lines the class reads are below 62 px of capital height…"
for (const s of legible.small) log(`${s.cap.toFixed(0)} px  ${s.text}`);
```

**It asks for large type, and that is the point**: about 60 px of capital height in a classroom at 1080p. A scene that
cannot hold its words at that size is carrying too many: split it into two scenes, or move words from the screen to the
voice. Never shrink below the rule to fit; if the design truly cannot meet it, the check fails and `direction.md` says why.
Write the sizes you actually set in `direction.md`: the measured smallest, not a size you meant to use.

### The order of work

As the promo's: **sources** (the reading, the questions, Stage 1, Q1), **concepts**, **beats** (the `SCENES` table:
name, start, end, lines, voice line, and `own` on an example of your own; every time anywhere is read from it), the
**design board** before any key, then **motion**, **checks** and **delivery**. Stage 1b runs once the beats are written.

**The concept is how the lesson is pictured, not a story that adds to it**: one visual model carried through the film —
a machine whose parts are the steps, a map whose regions are the categories, a journey whose stops are the stages — that
makes the material's own structure visible. A concept that needs a fact the material does not give is the wrong concept.

### Scenes

The film is **title → key terms → one scene per question → recap → end card**:

1. **Title** (3–4 s): the lesson as the brief names it, and *"N questions"* — what the class is about to be able to answer.
2. **Key terms** (5–10 s, where the questions need two or more terms the class may not know): each term and its
   definition, the material's, in one frame. Terms defined before they are used make the explanation easier to follow.
3. **Each question** (20–35 s): **the question first**, on screen and in the voice, held long enough to read twice; then
   **the build** — one idea per beat, a picture made of the material's content that grows as the voice reaches each part
   (a labelled diagram drawn part by part, a process as arrows, a timeline, a worked example line by line, a comparison
   side by side); then:
   - **Give the answers**: **the answer**, in one sentence, the material's, set large and held, with its source line
     (*"Chapter 4, p. 41"*, a footnote — `desc: 'source line'`, as the report type sets one).
   - **Leave them for the class**: no answer. The scene ends on **a pause card**, the question again with *"Pause and
     discuss"*, held 3 seconds so the teacher can stop the film on it. The answer goes in `teacher_notes.md`, never on
     screen or in the voice.
4. **Recap** (5–10 s): every question in one frame — with its one-line answer under *Give the answers*, or as *"Can you
   answer these?"* under *Leave them for the class*.
5. **End card** (4 s): the material used — its title as it gives it and the pages — and *"Made from <the material> for
   <the lesson>"*, and every photograph's credit. No school name, logo or teacher's name unless the brief gives one.

**Each question's scene is one encoded part**, and a part boundary falls on its first frame, so the teacher's notes can
give every question's start time and a teacher can skip to it. A part too long to encode in one script is split at a
held moment inside it, as the promo type says.

**The length is the brief's.** Sixty seconds holds about two questions, two minutes about four, three minutes five. If
the questions will not fit, ask in Q1 which to drop or whether to lengthen; never shorten the film quietly, and never
rush a build to fit — a learner cannot rewind a classroom.

### Narration

**A voice unless the brief says none (`Narration: Disabled`).** The screen carries the picture and the key words; the
voice carries the explanation between them. Speak each line with `Assets.speak`, one line a call, and time each beat to
its recording:

```javascript
const spoken = await Assets.speak('<the beat\'s line>', { voice: 'Kore', path: 'audio/q1-2.wav' });
if (!spoken.success) error(spoken.remedy);
const line = Motion.speech(spoken.text, { audio: spoken.path, start: 1.0 });
if (line.unsaid.length) error('the recording says more than the line: ' + line.unsaid.join(' '));
```

- **About 130 words a minute** for a class, slower than a promo: two minutes is about 250 words.
- **The voice says the material's terms exactly as the screen spells them**, and a figure as the screen shows it.
- **Words on screen are the key words, not the sentence the voice is saying.** A full sentence on screen and the same
  sentence spoken split a learner's attention between reading and listening; the screen carries the term, the label, the
  answer. Every claim the voice makes is still on screen in fewer words, or is a step of the build the picture shows.
- **The voice makes no claim Stage 1b has not confirmed**, and never says an answer under *Leave them for the class*.
- **Silent films** (`Narration: Disabled`): the teacher talks over it. Every step of the build then needs its key words
  on screen, and each beat holds longer; `teacher_notes.md` gives the teacher the line for each beat.
- **Record the lines in scripts of their own, a few at a time**, and encode the parts silent, adding the voice at the
  join with `Motion.joinVideos([...], 'output.mp4', { audio })`, as the promo type says.

The build follows principles from multimedia learning research — words and the picture they describe together in space
and time, cues that point at what the voice names, one idea at a time, terms before they are used. These are Richard
E. Mayer's (*Multimedia Learning*); the book is not in `reference/`, so they are this studio's reading of it, not quotes.

### Visual style

- **Every scene has a picture made of the material's content**: a diagram, a process, a table, a worked example. A scene
  of words alone is a slide.
- **Labels on the parts, not in a legend**: a part's name sits beside it, with a leader line if needed, so the eye never
  hunts between a key and the thing. A label with a leader is `comp.callout({ target, text, family, start })`: the word
  appears as the voice says it and an arrow draws itself to the part. Name the target by its `desc` (or give its point),
  leave the side to it, and let it find room clear of the drawing and inside title-safe. Its default `size` is a
  screen's, not a classroom's: give it the back-row size below. **Once the scene is drawn, put
  each callout's `problems` to `Stage.check`**; an empty list is the pass. A label at the classroom floor that cannot
  find room says so there, and the remedy is a smaller drawing or fewer labels at once, never smaller type.
- **Point at what the voice names**: as the voice reaches a part, that part stays lit and the rest recedes; one cue at a
  time. Once the scene is drawn, give every step in one call, `comp.focus([{ at, on: 'a desc' }, …, { at, on: null }])`,
  `null` being the overview: the rest is mixed toward the ground rather than faded, so nothing behind shows through.
  **Put `focus.problems` to `Stage.check`** as you do a callout's. A focused composition is captured as frames or video,
  never `toSvg`.
- **Build, never dump**: a diagram arrives part by part with the explanation; the whole is shown together only once
  every part has been named.
- **A picture that regroups moves its own parts**: a word's parts in a row becoming its tree, a list sorting into
  groups, a term travelling to the part it names. Lay out each state as data (`Layout.tree` for a hierarchy,
  `Layout.grid` or `Layout.columns` for rows) and move between them with `Motion.match`: each part glides to its new
  place and what is new arrives once they have settled. Pass `leave: 'first'` when a part moves into a place another
  is leaving, `arc: true` when parts trade places, and a state's `leaveTo` when where a part goes is the point (Manual
  25 §5f). Never key the cards one by one, and never cut to a new diagram where the old one could have become it: the
  move is the explanation.
- **Figures arrive whole** — never a counter ticking up, never a character cascade on a number; **cuts and wipes, not
  dissolves**; no motion blur on text; one slow camera move a scene at most, **never while something is being read**.
- **Two texts never touch, and every text is title-safe**, checked at each scene's key moment before encoding.
- **The design board before motion**, a frame per scene, with `treatment.md` and `dos.md`, as the instructions say.
  `process.pdf` carries the reading, the questions with their answers and pages, and the Stage 1b confirmations.

### More than one audience

The instructions' *More than one audience* holds: **the lesson is shared and only its language is the audience's.** The
same questions, answers, terms, examples and scenes in every film, read once from the material. A term in another
language is the one the material uses if it is in that language; otherwise it is translated, the material's term kept
beside it in brackets the first time, and the translation is listed in Q1 for the teacher. Figures as each locale writes
them (`Locale.number`), **never a currency or a unit converted**.

### The read-back — after delivery

**`Verify.film(comp, 'output.mp4', { computed })`** is the instructions' read-back. Every text on screen must come back with
a source: `document` with its page for the material's words and figures, `brief` for the questions as the teacher typed
them, `computed` with its working for an example of your own, `photo credit` for a line of `Photo.credits()`. A line that comes back as `own words` was confirmed in
Stage 1b, and `teacher_notes.md` carries its quote. An `unsourced figure` comes off the screen. The check records its own
verdict; do not write one for it.

### teacher_notes.md — written for the teacher, delivered with the film

At the project root, in plain words. It is the film's companion and the answer key:

1. **The film at a glance**: the lesson, the material and pages used, the length, and **each question's start time**
   (and its pause card's time under *Leave them for the class*), so the teacher can skip to it or stop on it.
2. **One section per question**: the question; **the answer in the material's words, with its quote and page**; what
   the film shows for it, beat by beat; the terms it uses with their pages; any example of our own, marked.
3. **For an exercise set, the solutions**: each exercise and part, under the skill it needs, with its solution worked
   in the script — the working as the material would set it out, and the result. Where the material prints answers,
   whether they agree.
4. **For the teacher to check**: every point that looked wrong or out of date (quoted, paged, and left off the screen),
   every question the material did not answer, every reading of a diagram or photo the teacher has not confirmed,
   every symbol whose reading the teacher has not confirmed, and every photograph the teacher has not confirmed, with
   its description and licence.
6. **Photographs**: each one, what it pictures, its credit line, and where it came from (`photo.sourceUrl`).
5. **What the film leaves out**: the material's other ideas, one line each with its page, so the teacher knows what it
   does not cover.

### Questions, for a lesson

- **Q1** (after the reading, before any design): the questions — the teacher's, or proposed from the material with
  their pages, or the skills an exercise set needs with every exercise under its skill; each with the material's
  answer, quote and page, its terms, its figures marked found or not, and how each symbol was read; the
  scene list with its length per scene and what does not fit; every example of our own; every point that looked wrong;
  under *Photographs, credited*, each photograph with its description and licence, and each name left in type with why;
  under *Match the material's look*, the swatches.
- **Q2** the pace and the voice, for these learners: proposed from the brief's description of them.
- **Q3** and **Q4** as the instructions say: the design board, then the sheet.

### direction.md

The learners first — who they are and what they know, as the brief has it — then the material (file, what it is, pages,
**who read it**: `provenance.model`, any fallback). Then **one section per question**: the question as asked, the answer,
every line with its quote and page, every computed value with its working, and anything left out and why. Then the
shared system — the concept, the type, the palette and each concept's colour (yours with reasons, or the material's with
its pages and whether the teacher confirmed it), *Shown on* with the computed minimum cap height beside the smallest line
the class reads — and the pace with its evidence. With several audiences, one section per audience, then *Between the
audiences*. The read-back's result goes last.
