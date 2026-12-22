# Working on Rewind

Rules for anyone changing this code, people and AI tools alike. Read this first, then the document that covers what you're changing.

| Read | For |
|---|---|
| [PROJECT_CONTEXT](docs/PROJECT_CONTEXT.md) | what Rewind is, what matters most, how to build and test it |
| [ARCHITECTURE](docs/ARCHITECTURE.md) | how it works, who does what, what both apps must do the same, what to be careful with |
| [DECISIONS](docs/DECISIONS.md) | why it's built this way; check it before "improving" something odd |
| [CODING_STANDARDS](docs/CODING_STANDARDS.md) | how code, comments and tests are written here |
| [TECHNICAL_DEBT](docs/TECHNICAL_DEBT.md) | known problems and limits |
| [DEPENDENCIES](docs/DEPENDENCIES.md) | what it relies on |
| [CHANGELOG](CHANGELOG.md) | what changed in each version |

## Never

- **Delete a user's clip.** Clips go to the Trash or Recycle Bin. A recording that failed keeps whatever can be played.
- **Block capture.** Nothing on a capture thread waits for the drive, the network or the UI.
- **Commit a key, certificate or password**, or anything that names a person or a path on their computer.
- **Commit, push or release without being asked.** Show release notes before publishing.
- **Say something works without running it.** Say what you ran, what you only read, and what couldn't be tested.
- **Hide an error or silence a warning** to get a clean build.

## Before you write

1. Look for what's already there. Search both apps: most features exist in both, usually in files with the same name.
2. Find every caller of what you're about to change.
3. Write down which files change, what they touch, what could break, and how you'll test it.
4. Check how a system API really behaves, in its documentation or with a small test. Don't guess.
5. If you don't understand why something is done, read DECISIONS and the comments around it before changing it.

## While you write

- The smallest change that does the whole job. No rewrites, no "while I'm here", no new layers for later.
- Don't remove or weaken a feature unless that's what was asked for.
- A new dependency needs a reason written in DEPENDENCIES.
- Changing something in [Shared rules](docs/ARCHITECTURE.md#shared-rules) means changing both apps.

## Before you call it done

1. Build it and run the self-test (see PROJECT_CONTEXT). New logic and fixed bugs get a check there.
2. Go through the callers again.
3. Update the documents your change made wrong. A shortcut goes in TECHNICAL_DEBT, a real choice in DECISIONS, anything users notice under "Unreleased" in CHANGELOG.
4. Report plainly: verified, not tested, left over.

A change to only one app is fine when the other doesn't need it or can't be built where you are. Say so, and add it to TECHNICAL_DEBT if it's owed.
