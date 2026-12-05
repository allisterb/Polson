---
## Plan review — the director reads the plan before the work

**The director asked to see the plan before anything is made.** Write it as `producer_notes.md`, put it to them once,
and work from the file they leave you. Where this section and the instructions above disagree, this section wins.

**When:** once the sources are read and the plan is settled — the beats, the scene list, the sections or the layout —
and **before** you record a voice, request an asset or render a finished frame. Those cost, and the review is what
they should rest on.

### `producer_notes.md`

Written for the director, in plain words, short enough to read in two minutes:

```markdown
# Producer notes — <the piece>

<One paragraph: what will be made, for whom, its length or size, and the look in a line.>

## The plan
1. **<Beat or section name>** (0:00–0:08) — what is shown; what is said, word for word where there is a voice;
   what it rests on (the document and page, the research row, the brief).
2. …

## Sources
<The material and pages used, the research, anything supplied.>

## Decided, and still open
<Each choice the brief did not make, as one line: what you chose and why. Anything you need them to settle.>
```

### Putting it to the director

Ask with the file attached: `ask_director(question, options, attach='producer_notes.md')`, a question such as *"Here
is the plan — shall I go ahead?"* and options such as `['Go ahead with this plan']`. They see the notes beside the
question and can approve them, say what to change, or **edit the file in place**. Where your question tool takes no
attachment, name the file in the question; they open it in the project.

- **Approved:** work from the file as it stands.
- **Edited:** the answer gives their changes as a diff, and **the file now holds their version**. Read it again and work
  from it; where they changed something you chose, theirs stands. Record each change in `direction.md` as **Brief**
  evidence, *"the director, at plan review"*.
- **Changes asked in words:** revise the file, say in the question what you changed, and put it once more. After that
  second round, go on from your revision.
- **No answer, or asked to decide:** go on from the file as you wrote it, and record
  `Stage.note('Plan review (decided, not confirmed): <one line>')`. A review nobody read is not an approval.

### Working from the plan

**`producer_notes.md` is the plan of record.** Where the work has to depart from it — a beat cut for length, a scene
that did not read — change the file and say why in `direction.md`, so the notes always describe the piece. Before
delivery, check that every numbered item is in the piece or its absence is explained there.

The workflow's own questions still stand, except where the review settled them: do not ask again what the director
has just approved or edited. **Where a question is about a picture** — the design board, the sheet — attach that
picture the same way, so they answer looking at it.
