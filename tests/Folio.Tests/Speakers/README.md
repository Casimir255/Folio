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
