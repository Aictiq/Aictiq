# Retrospectives

A retrospective (retro) is where a team looks back on a sprint: what went well, what did not,
and what to change. Each sprint has at most one.

## Start a retro

Once a sprint has started, anyone who can work in the project (a project Member or above)
can start its retro. Agents cannot, since whoever starts a retro facilitates it:

- on the sprint's page, with **Start retro**;
- on the team's **Sprints** list, with **Start retro** on the sprint.

Starting it again, from either place or by two people at the same moment, opens the retro the
sprint already has. A planned sprint has no retro yet.

When you start it, you choose the columns the board begins with:

| Template | Columns |
|---|---|
| Went well / To improve / Actions (the default) | Went well, To improve, Actions |
| Start / Stop / Continue | Start, Stop, Continue |
| Mad / Sad / Glad | Mad, Sad, Glad |
| 4Ls | Liked, Learned, Lacked, Longed for |

Next to these, the dialog lists the templates saved for the team (**This team**) and for the
whole project (**This project**). A saved template carries vote limits too, and the retro
starts with them; a built-in one starts with 5 votes per person and at most 3 on one card or
group.

The retro gets its own copy of the columns, so one retro's changes never reach another.

### Save your own templates

A team that always runs the same format can save it. Under the team's settings, the **Retros**
tab lists the team's and the project's templates, and **New retro template** saves a name, 2 to
6 columns and the vote limits. In **Prepare**, **Save as template** under the columns saves the
board's saved columns and vote limits as a template of the team.

- The team's templates are managed by a project Admin or the team's lead, the people who
  manage the team's other settings.
- A template for every team of the project (**For every team of the project**) needs a project
  Admin.
- Everyone else who can see the project sees the templates and starts retros from them.
- A name is unique within the team, or within the project for a project-wide template,
  ignoring capitals. A team template may share a name with a project one.
- Changing or deleting a template changes no retro: each retro keeps the copy it started with.
- In an archived project, templates stay listed and cannot change.

The person who starts the retro is its **facilitator**. The facilitator runs it; everyone else
in the project takes part.

## Prepare the board

A new retro opens in **Prepare**. While everyone else waits, the facilitator can rename,
add, remove and reorder the columns: a retro has 2 to 6 columns, each with a name of up to
60 characters, and no two columns can have the same name (capitals do not count, so "Actions"
and "actions" are the same). Choose **Save columns** to keep the changes, then **Start writing** to open
the board. The columns are fixed from then on.

In Prepare the facilitator also chooses how private the cards are:

- **Hide cards while writing** (on by default): while people write, each person sees only
  their own cards. Everyone else sees how many cards each column has, nothing more, until
  the facilitator reveals them. Turn it off to let everyone see cards as they are written.
- **Anonymous cards** (off by default): cards never show who wrote them, to anyone, their
  authors included. Aictiq does not send a card's author to anyone's browser, and keeps it
  only so that you alone can edit your cards while writing.

Both choices are fixed once writing starts, so nobody writes a card under one rule and has it
shown under another. The retro shows them as badges under its title.

The facilitator can also turn on a **Mood check** (off by default): see
[Check the team's mood](#check-the-team-s-mood). It too is chosen in Prepare only. Turning it off
clears every score given so far, so turning it back on starts empty.

Under **Voting** the facilitator sets how many votes each person gets (**Votes per person**, 5
by default, up to 20) and how many of them can go on one card or group (**Most on one card
or group**, 3 by default), then chooses **Save limits**. The limits can change until voting
starts (through the API, also while writing and grouping) and are fixed from then on.

## Check the team's mood

With the mood check on, everyone who can work in the project is asked **How did this sprint
feel?** above the board, from 1 (Rough) to 5 (Great), while the retro is in Prepare or Write.
Scoring is optional: choose **Skip** to leave it. You can change your score with **Change**
until grouping starts; it replaces the one you gave. Guests and agents cannot score.

Your score is anonymous, also to you: after you score, Aictiq says only that your score is in,
never what it was. While scoring is open, everyone who can see the retro sees how many people
have scored so far, and nothing more. That count goes up as people score, so someone watching it
can tell roughly when a colleague scored, though never what they gave.

Once the facilitator moves on to Group, scoring closes and **Team mood** shows the team's
average and how many people gave each score, never who gave which. It shows only when at least
3 people scored; with fewer, it says how many scored and nothing else. How many gave each score
is the set of scores: in a small team, when everyone gave the same score, or when people compare
notes, a colleague's score can still be worked out. Waiting for 3 scores and for scoring to
close makes that harder, it does not make it impossible.

## Write cards

In **Write**, anyone who can work in the project adds cards: type in the box under a column
and press Enter (Shift+Enter for a new line), up to 500 characters. Each person can write up
to 50 cards on a retro, and a retro holds up to 500. You can edit or delete
your own cards until the facilitator moves on; nobody else can, the facilitator included.

When everyone is done, the facilitator moves on to Group: with cards hidden, the phase bar
offers this as **Reveal cards** and asks first (otherwise it is **Next: Group**). Every card
then shows, and cards can no longer be changed.

## Group related cards

In **Group**, anyone who can work in the project puts related cards together:

- drag a card onto another card in the same column. It joins that card's group, or the two
  start a new one. Dropping it on a group's frame joins the group too;
- drag a grouped card onto free space in its column (a **Drop here** area appears) to take it
  out of its group;
- from the keyboard, open a card's **Group with…** menu and pick a card or group of its
  column, or **Remove from group**.

Groups stay within one column. A group needs two cards: taking a card out of a group of two
ends the group. Choose the pencil next to a group's title to name it (up to 120 characters);
until then it shows as "Untitled group". Nobody's name is attached to a group or its title.

If someone else regrouped the same cards a moment earlier, your change is not applied and
the board reloads, so you can try again on what is there now. From **Vote** on, groups stay
as they are.

## Vote

In **Vote**, anyone who can work in the project spends their votes on what they most want to
discuss. Each group and each card that is not in a group has a row of dots: **+** adds one of
your votes, **−** takes one back. A card in a group has no dots of its own: vote for its group.
Above the board you see how many votes you have left, for example "3 votes left".

While voting, you see only your own votes. Nobody sees how many votes a card has, the
facilitator included, so nobody follows the crowd. Aictiq enforces the limits on the server:
no more votes than you have, and no more on one card or group than the facilitator allowed.

## Discuss

In **Discuss** the board turns into a list of the groups and the cards on their own, most votes
first, each with its total. Ties keep the board's order. The list shows how many votes each
got, never who gave them.

### Comment and react

While discussing, anyone who can work in the project (people and agents alike) can comment on
a group or a card on its own, and react to it with one of the six reactions item comments
offer (👍 👎 ❤️ 🎉 👀 ✅). Choose **Comment** under the line, type, and press Enter (Shift+Enter
for a new line), up to 1,000 characters of plain text. Choose **React** to add a reaction, or
a reaction's chip to take yours back. Guests read the comments and reactions but cannot add any.

**Comments and reactions follow the retro's anonymity, like its cards.** In an anonymous
retro a comment shows no name and no time, to anyone, its author included, and a reaction
shows only how many people chose it and whether you are one of them. Aictiq sends none of it
to anyone's browser. In a named retro a comment shows who wrote it and when, and pointing at
a reaction shows who reacted, as on an item.

You can delete your own comments while discussing; nobody else can, the facilitator
included. Comments cannot be edited. The **Delete** button appears only when you point at or
tab to your own comment, so a shared screen does not show which comments are yours. Comments
are listed in the order they were written. There are no mentions or notifications: a comment
only refreshes the retro on everyone's screen.

Once the retro is done, its comments and reactions stay as they are, read-only.

## Turn what you discussed into actions

While discussing, and after the retro is done, the facilitator chooses **Make an action** on a
card or group. The action is a real work item of the team:

- **Title** starts as the card's text (or the group's title); change it as you like.
- **Type** is a story by default. Choose **Task under a story or bug** to add it below existing
  work, and pick that story or bug.
- **Owner** and **Due date** are optional.
- **Add to the next sprint** puts a story straight into the team's earliest planned sprint
  instead of the backlog. A task follows its parent's sprint instead.

Choose **Create action**. The item appears in the team's backlog (or the sprint), on the board
and in search, labelled `retro-action`, so `label:retro-action` finds every action. Its
description quotes the card and links back to the retro. It never says who wrote the card,
also in an anonymous retro: the item shows the facilitator as the person who created it.

Under the list, **Actions** shows each action with its key, its current state, its owner and its
due date, as the item is now: closing or reassigning the item shows here too. The facilitator
can unlink an action from the retro; the item itself stays. Deleting the item removes its
action. The team's **Retros** list shows how many actions each retro has and how many are
still open.

## Start from last time's actions

A retro opens with **Previous actions** above the board, in every phase: the actions of the
team's most recent retro whose sprint started before this one (a sprint without a retro is
skipped) that are not done or dropped.
Each shows its key, its current state and its owner, as the item is now, and links to the
item; the link beside the heading opens that retro. Choose the heading to fold the list away.
When everything from last time is closed it says so; a team's first retro has no such list.
Only the previous retro counts: an action left open from two retros ago is not carried on.

## Check the sprint's facts

Beside the board (under it on a narrow screen), **Sprint facts** shows what the sprint report
recorded for the retro's sprint: committed and completed work, what was added and removed
mid-sprint, what was carried over and what was cancelled. **Velocity** compares the points the
sprint completed with the team's average over its other recent sprints, leaving this sprint out
of that average. Committed work is recorded when the sprint starts, and completed and
carried-over work when it completes, so those numbers do not change afterwards. Added, removed
and cancelled are worked out from the sprint's scope history and the items as they are now
(their current estimates, and their current state for cancelled work), so re-estimating or
reopening one of those items later changes them. While the sprint is still running, the panel
says completed and carried-over work are recorded when it completes, and shows only what is
already known.

## Move through the phases

A retro goes through **Prepare**, **Write**, **Group**, **Vote**, **Discuss** and **Done**, in
that order. The bar above the board shows every phase, with the current one highlighted. Only
the facilitator moves the retro on, with **Next** (for example **Next: Group**). Everyone's
screen follows within about a second.

The facilitator can also skip ahead by choosing a later phase in the bar; skipping asks
first. A retro only moves forward: it never goes back to an earlier phase.

**Done** ends the retro, and asks first. A finished retro is read-only: its board, columns
and timer no longer change, and it cannot be reopened. The facilitator role can still be
handed on.

## Use the timer

The facilitator can start a countdown of **3 min**, **5 min** or **10 min** in any phase
from Write on, start another one to restart it, or **Stop** it. Everyone sees the same time
left, because it counts down on the server's clock rather than each device's. At zero it
shows **Time's up** and stays there: the timer never moves the retro on by itself. Moving to
another phase stops it.

## Find a team's retros

**Retros** in the sidebar lists the selected team's retros, newest sprint first, in two parts:

- **In progress**: the retros that are not done yet, with each one's phase, facilitator, cards
  and open actions. Choose one to open its live board.
- **Past retros**: the retros that are done, with the day each was done, its sprint and its
  dates, how many actions it made and how many of them are still open. Choose one to open its
  board, read-only.

The open count is worked out from the action items as they are now, every time the list
loads, so closing or reopening an action's item anywhere shows in the list within about a
second, for past retros too. A sprint that has a retro also shows **Open retro** on its page
and in the sprints list.

## Export a retro

From Discuss on, and once the retro is done, **Export** at the top of the retro offers two
downloads:

- **Markdown**: the retro's facts (project, team, sprint, phase, facilitator, whether cards are
  anonymous, the vote limits), then every group and card in the order of the Discuss list, with
  its column, its votes and the actions made from it, then the list of actions with their
  state, owner and due date.
- **CSV**: one row per card, with the columns `column`, `group`, `card`, `card_votes`,
  `group_votes`, `rank` (the place of the card's group, or of the card on its own, in the
  Discuss list), `card_actions` and `group_actions` (item keys), and `author` when the retro is
  not anonymous. The file is comma-separated UTF-8; where a spreadsheet expects semicolons
  (Excel in many European locales), open it with **Data > From Text** and choose comma.

An export is your own board on paper: it holds exactly what the retro shows you and nothing
more. In an anonymous retro it names nobody, not even to the author, and the CSV has no
`author` column at all. Through the API an export works in every phase, and follows the same
rules: while cards are hidden it holds only your own cards and how many others there are, and
before Discuss it has no vote totals. A cell that starts like a spreadsheet formula (`=`, `+`,
`-`, `@`) is written with a leading apostrophe, so it opens as text.

## Share the summary

When the retro is done, Aictiq writes a summary page to the project's wiki, under a top-level
page called **Retros** that it makes the first time (you can rename or move it; new summaries
still go there). The page is called `Retro: {sprint} ({team})` and holds:

- the team, the sprint's dates, the facilitator, when the retro was done, how many cards it had
  (and whether they were anonymous), and the mood result when the retro shows one;
- the sprint's numbers from the sprint report: committed, completed, carried over or still
  open, added and removed after the start, cancelled (in points too when the team estimates in
  points);
- the five topics with the most votes, each with its cards' text;
- the actions, with their state, owner and due date;
- a link back to the retro.

The page never says who wrote a card, in an anonymous retro or not. A **Wiki summary** link at
the top of the done retro opens it; it appears a moment after the retro closes. If a done
retro has no page (it was closed before summaries existed, or its page was deleted), the
facilitator can write one with **Update summary**.

There is one page per retro. Adding or unlinking an action after the retro is done rewrites it,
as a new revision of the same page. When something else has changed, such as an action's owner
or state, the facilitator can choose **Update summary** to rewrite the page from the retro as it
is now; if nothing changed, no revision is added. A rewrite replaces any edit made to the page
by hand, so add your own notes on another page.

The retro can also be announced in your organization's shared chat channels (Slack, Discord or
Telegram). An admin turns on **Retro completed** for a channel in the organization's
notification settings; it is off until then. The message says which sprint and team, how many
cards, topics and actions (and how many actions are open), the mood average when there is one,
and links to the retro. It never carries card text, group titles or names, because people
outside the project may be in the channel. It is sent once, when the retro is done; updating the
summary later does not send it again.

## Let agents read the outcome

Coding agents connected to Aictiq can read a retro's board and ranking (`get_retro`) and its
actions (`list_retro_actions`), then pick the actions up like any other item. They can also
write a card (`add_retro_card`), but only while the retro is in Write; they cannot start a
retro or move it on. An agent sees only what the identity it signs in as would see, and in
an anonymous retro nothing it gets says who wrote anyone else's card. The CLI has the same reads:
`aictiq retro list`, `aictiq retro view` and `aictiq retro actions`. See
[Agents](../agents.md#retros) for the details.

## Hand off facilitation

If the facilitator is away, the retro does not have to wait. The facilitator, a project Admin
or the team's lead can choose **Hand off** on the retro and pick someone else. The new
facilitator must be a person (not an agent) who can work in the project.

## Who sees a retro

A retro is visible to exactly the people who can see its project, the same rule as for
sprints. Guests can read it but not take part. In an archived project, retros stay readable
and cannot change.

Anonymity hides authors from the other people in the retro. It does not hide them from
whoever runs the Aictiq server: the database still records who wrote each card, each comment
and each reaction.

An export follows the same rules as the board: anyone who can see the retro can download it,
and it never shows more than their own screen.

The mood check shows the same result to everyone who can see the retro, Guests included, and
never who gave which score. Like card authors, scores are stored per person on the server.

Retros and retro templates are not included in project archives yet.
