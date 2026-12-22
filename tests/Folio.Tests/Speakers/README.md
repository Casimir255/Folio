# Who says what: the marked-up scenes and novels

These files are how Folio checks its "who is speaking" step. Every line of speech in them has its true speaker
marked, so a test can count how many lines get a character's voice and how many of those get the right one.

## What's here

- `modern.txt`: nine short scenes in a present-day style (first person, present tense, action instead of
  "he said"), written for Folio and marked by hand. Each line is `speaker|paragraph`; `=` starts a book, `==` a
  chapter, `-` marks a quote that isn't anyone talking. These are scored every time the tests run.
- `pdnc.py`: turns the novels of the corpus below into the files the scoring reads. The novels themselves aren't
  kept in this repository; they are fetched when someone wants the full score.

## The novels

The speakers in the novels were marked by the **Project Dialogism Novel Corpus** (PDNC): 28 novels, 48,782 lines
of speech, free to use under the [CC-BY 4.0](https://creativecommons.org/licenses/by/4.0/) licence:

> Krishnapriya Vishnubhotla, Adam Hammond and Graeme Hirst. 2022. *The Project Dialogism Novel Corpus: A Dataset
> for Quotation Attribution in Literary Texts.* LREC 2022. <https://aclanthology.org/2022.lrec-1.628/>
>
> <https://github.com/Priya22/project-dialogism-novel-corpus>

The weights in `SpeechModel.cs` were fitted to these novels and to `modern.txt`.

## Scoring whole books

A few of the novels are not in the public domain everywhere, which is one reason they stay out of the repository.
To score all of them:

    git clone https://github.com/Priya22/project-dialogism-novel-corpus pdnc
    python3 tests/Folio.Tests/Speakers/pdnc.py pdnc/data /tmp/books
    FOLIO_SCORE_BOOKS=/tmp/books FOLIO_SCORE_OUT=/tmp/score.md dotnet test --filter "FullyQualifiedName~Whole_books"

That writes the score table, plus every wrong voice (`.mistakes.txt`) and every line left to the narrator
(`.left.txt`), and fails if the score has dropped below what it was when the weights were last fitted. To fit the weights in `SpeechModel.cs` again after adding a clue:

    FOLIO_SCORE_BOOKS=/tmp/books FOLIO_FIT_OUT=/tmp/fit.txt FOLIO_FIT_ROUNDS=150 dotnet test --filter "FullyQualifiedName~The_model_is_fitted"

`FOLIO_FIT_HALVES=1` also fits on half the books and scores on the other half, to show what to expect on a book
it has never seen.

## Asking a local model about the unsure lines

About half the lines in a novel have no clue in the text that settles who says them. For those, the listening job
asks the local model: it reads the scene written out as a script and picks, for each unsure line, between the two
to five people it could be. Nothing is generated: the answer is read from how likely the model finds each letter,
so it comes with a confidence, and the pick goes into `SpeechModel.cs` as one more clue with its own weight. A
line the model was asked about needs to be a little surer than other lines before it gets a voice
(`SpeechRules.AiSureEnough`).

To compare models on the same unsure lines (GGUF files, `;` between them):

    FOLIO_SCORE_BOOKS=/tmp/books FOLIO_AI_MODELS="/models/a.gguf;/models/b.gguf" FOLIO_AI_LINES=600 \
      FOLIO_AI_OUT=/tmp/ai.md dotnet test --filter "FullyQualifiedName~Local_models_are_compared"

That writes a table for each model and saves its answers (`.picks.tsv`). To find how much a model's answer should
count next to the other clues, on half the scenes and scored on the other half:

    FOLIO_SCORE_BOOKS=/tmp/books FOLIO_AI_PICKS=/tmp/ai.<model>.picks.tsv FOLIO_AI_OUT=/tmp/ai-fit.md \
      dotnet test --filter "FullyQualifiedName~The_weight_of_the_models_pick"

What that gave in December 2026, on a 4-core CPU with no GPU, all models as Q4_K_M GGUF files:

| Model | Licence | File | Memory | Time per unsure line | Right on its own | Unsure lines that gain a voice |
|---|---|--:|--:|--:|--:|---|
| Qwen2.5 1.5B Instruct | Apache 2.0 | 1.0 GB | 1.3 GB | 2 s | under half | none worth having |
| Qwen3.5 0.8B | Apache 2.0 | 0.5 GB | 0.8 GB | 2.1 s | 35 to 59% | about 1 in 15 |
| **Qwen3.5 2B** | Apache 2.0 | 1.3 GB | 1.6 GB | 4.4 s | 40 to 67% | about 1 in 7; 95% of them right on a first sample, 68% on a second (see below) |
| Qwen3.5 4B | Apache 2.0 | 2.7 GB | 3.1 GB | 8.9 s | 56 to 62% | about 1 in 5 on a first 204 lines; not switched on until its own weight is fitted |
| Phi-4 mini | MIT | 2.5 GB | 3.1 GB | 7.1 s | 53 to 57% | more, but only 72 to 84% right: too sure of itself |
| Gemma 4 E2B | Apache 2.0 | 3.1 GB | | | | LLamaSharp 1.1.2 has no chat template for it |

"Right on its own" is the model's first pick with no other clue, on the classics and on the present-day scenes.
The last column is with the clues weighed in. `SpeechAsk.CanAsk` lists the models that were scored: any other
model is not asked, because the weight was fitted to these and a weaker or cockier model at that weight would put
wrong voices on lines.

### Why it is off unless an admin turns it on

Qwen3.5 2B's weight was fitted on a first sample of 595 unsure lines (508 from the classics, 87 from the
present-day scenes). On that sample its picks gave 85 of the classics' lines a voice and 81 were right (95%). A
second sample, 560 different lines from the same novels, was asked with the same weight: 71 lines gained a
voice and only 48 were right (68%). Asking the first sample again gave the first result again, so the samples
differ, not the runs.

| Sample | Unsure lines asked | Given a voice | Right |
|---|--:|--:|--:|
| Classics, first (`FOLIO_AI_LINES=600`) | 508 | 85 | 81 (95%) |
| Classics, second (`FOLIO_AI_LINES=500`) | 560 | 71 | 48 (68%) |
| Classics, both | 1,068 | 156 | 129 (83%) |
| Present-day scenes (the same 87 lines both times) | 87 | 9 | 9 |

The mistakes come in clusters. In one two-person exchange of *Howards End* the model heard the same sister in
six lines out of eight; the turns then put the two of them the wrong way round for the whole exchange, at 95 to
99% "sure". Four more were the right person under another name ("Lizzy" for Elizabeth, "James" for Jim), which
in the app is still a different voice. The first sample had the opposite luck: 29 of its 85 lines came from one
long exchange the model read correctly.

No stricter rule fixed it without giving the gain away. A higher bar does not help (the wrong lines are the
surest ones). Asking that the model's own pick agree, that the clues' own favourite agree, or both, leaves the
second sample at 70 to 79%. Only "the model's picks agree with the final answer for at least two thirds of the
lines asked about in that stretch of talk, and for this line with at least 0.7" kept the wrong voices out (37
lines over both samples, 36 right), and that is 3 or 4 lines in 100 asked: not worth the questions.

So the picks are a setting (`Folio:Ai:SpeakerPicks`, or the tick box on the AI settings page), off to begin
with. With it off the clues in the text decide alone: about half of all lines get a character's voice and 96%
of those are right. With it on, roughly 9 more lines in 100 get a voice and, going by the classics, about one
in six of those is the wrong one. The present-day scenes did better, but they are few and were written for
these tests.

Things that were tried and made it worse: a "someone else" answer (the small models choose it three times out of
four), listing the names once for the whole scene rather than under each question (67% right fell to 42%), and a
worked example before the scene (67% fell to 49%).
