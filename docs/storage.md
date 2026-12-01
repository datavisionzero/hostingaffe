# Storage

Every table the instance holds, what each column is for, which rules the
database keeps and which the write path keeps, and the one value that is
derived on read rather than written. [`api.md`](api.md) is the surface over it;
[`CONTEXT.md`](../CONTEXT.md) spells every name used here, and
[Vision.md §7](../Vision.md#7-domain-model) is where the model was decided.

EF Core declares these tables and owns the migrations that apply themselves on
start ([`codebase.md`](codebase.md)). The SQL below is the shape, not the
migration: names and types are binding, the exact DDL is the migration's.

The foundation is a copy of planaffe with planaffe's domain cut out
([ADR 0001](adr/0001-the-foundation-is-a-copy-of-planaffe.md)), so identities,
tokens, sessions, the page and the history arrived whole and are described here
as they now stand rather than as planaffe has them.

## Conventions

- **Every table names its columns in `snake_case`**, and so does the API. A
  column and the field it answers as have the same name.
- **A closed set is text, not a number**, and a check constraint lists the
  words. `status in ('planned', 'active', 'retired')` can be read; `status in
  (1, 2, 3)` has to be looked up. The spelling is the contract's — the snake
  case of the name.
- **Every timestamp is `timestamptz`**, written in UTC.
- **Every index is declared**, none inferred. The convention that puts one on
  every foreign key is switched off, because nothing reads by `created_by`. The
  list below is the schema; a test compares it against a migrated database.
- **A soft delete is `deleted_at` and `deleted_by`**, and the row stays until
  the purge takes it ([planaffe ADR 0013](https://github.com/datavisionzero/planaffe/blob/main/docs/adr/0013-deleting-is-a-soft-delete-with-a-floor-and-identities-are-never-deleted.md)).
  A unique index over a handle covers deleted rows on purpose, so that a restore
  never lands on a name somebody else has taken.
- **`updated_at` is the version** a guarded write is compared against
  (`api.md`, Concurrency); no row carries a separate version column.

## Identities and tokens

Every record of who did something — the author of a page, who last touched a
machine, every history row — points at one table, so that a user and an agent
are the same kind of thing to everything that references them (`CONTEXT.md`,
Identity). EF Core maps this as one hierarchy in one table.

```sql
create table identity (
    id                     uuid        not null primary key,
    kind                   text        not null check (kind in ('user', 'agent')),
    name                   text        not null,
    administrator          boolean     not null default false,
    owner_id               uuid        references identity (id),  -- the agent's creator
    created_at             timestamptz not null,

    email                  text,                                  -- users only
    normalized_email       text,
    user_state             text,                                  -- invited, active, deactivated
    password_hash          text,
    bootstrap_exchanged_at timestamptz,

    metadata               jsonb,                                 -- what an agent says about itself
    metadata_reported_at   timestamptz,

    check (kind = 'user'  and owner_id is null
        or kind = 'agent' and owner_id is not null and not administrator)
);

create unique index identity_name  on identity (lower(name));
create unique index identity_email on identity (normalized_email) where kind = 'user';
```

**Names are unique across both kinds**, case-insensitively, because the API and
the CLI address identities by name and a name that could mean two things is no
address.

**An agent is never an administrator** and always has an owner — held by the
check constraint, not only by the write path
([planaffe ADR 0015](https://github.com/datavisionzero/planaffe/blob/main/docs/adr/0015-a-token-is-an-agent-or-a-users-key-and-an-agent-is-never-an-administrator.md)).

**Identities are never deleted.** There is no `deleted_at` here and never will
be; a user is deactivated by changing `user_state`.

```sql
create table token (
    id          uuid        not null primary key,
    identity_id uuid        not null references identity (id),
    kind        text        not null check (kind in ('user', 'agent')),
    prefix      text        not null,   -- the first characters, for recognising it in a list
    secret_hash bytea       not null,
    created_at  timestamptz not null,
    revoked_at  timestamptz
);

create unique index token_secret_hash on token (secret_hash);
create unique index token_agent       on token (identity_id) where kind = 'agent';
```

**An agent has exactly one token** — the partial unique index is what says so.
A user has as many as they create, each revocable on its own. The secret is
never stored, only its hash; `prefix` is what a person recognises a row by.

```sql
create table one_time_secret (
    id                       uuid        not null primary key,
    user_id                  uuid        not null references identity (id),
    purpose                  text        not null
        check (purpose in ('invitation', 'password_recovery', 'email_change')),
    secret_hash              bytea       not null,
    pending_email            text,
    pending_normalized_email text,
    created_at               timestamptz not null,
    expires_at               timestamptz not null,
    used_at                  timestamptz,

    check ((purpose = 'email_change') = (pending_email is not null))
);

create unique index one_time_secret_hash        on one_time_secret (secret_hash);
create unique index one_live_secret_per_purpose on one_time_secret (user_id, purpose) where used_at is null;
```

**One live secret per user per purpose**: asking for a second recovery link
replaces the first rather than leaving two doors open.

```sql
create table browser_session (
    id           uuid        not null primary key,
    user_id      uuid        not null references identity (id),
    secret_hash  bytea       not null,
    created_at   timestamptz not null,
    last_used_at timestamptz not null,
    expires_at   timestamptz not null,
    revoked_at   timestamptz
);

create unique index browser_session_hash on browser_session (secret_hash);
create        index browser_session_user on browser_session (user_id, created_at desc);
```

The cookie carries the secret and nothing else; the session list a person sees
is read by `browser_session_user`, newest first.

```sql
create table device_login (
    id                  uuid        not null primary key,
    device_code_hash    bytea       not null,
    user_code           varchar(8)  not null,
    created_at          timestamptz not null,
    expires_at          timestamptz not null,
    approved_at         timestamptz,
    approved_by_user_id uuid        references identity (id),
    denied_at           timestamptz,
    redeemed_at         timestamptz,
    issued_token_id     uuid        references token (id)
);

create unique index device_login_code_hash on device_login (device_code_hash);
create unique index device_login_user_code on device_login (user_code)
    where approved_at is null and denied_at is null;
```

One `ha login` in flight (ADR 0005). The row keeps the **hash** of the long
device code the CLI polls with and never the code, the way a token row does;
what it can read back is the short user code a person types, which admits
nobody on its own. The unique index is on the ones still waiting, so that a code
a person types names exactly one login.

Where a login has got to is read from the four moments rather than stored as a
state: redeemed, then denied, then expired by `expires_at`, then approved, then
pending. That order is the order of what already happened — an approval nobody
collected in time reads as expired, so a device code left behind in a CI log is
worth nothing an hour later. `issued_token_id` says which token it produced, and
the poll that collects it claims the row in the same transaction: a device code
works once.

```sql
create table identity_metadata (
    id          uuid        not null primary key,
    identity_id uuid        not null references identity (id),
    reported_at timestamptz not null,
    metadata    jsonb       not null
);

create index identity_metadata_identity on identity_metadata (identity_id, reported_at);
```

What an agent reported about itself, kept as a trail beside the current one on
`identity`.

## MCP client registrations and grants

The integrated OAuth server uses three tables. A dynamic registration starts
with a 24-hour expiry. The first approved grant clears that expiry in the
transaction that records consent. New registrations remove expired pending
rows. A confidential client's secret is shown once and stored as a SHA-256
digest. Clients identified by a published metadata document have no
registration row.

```sql
create table oauth_clients (
    id                      varchar(32)  primary key,
    name                    varchar(120) not null,
    auth_method             varchar(32)  not null,
    redirect_uris           text[]       not null,
    secret_digest           bytea,
    registration_expires_at timestamptz
);
create index ix_oauth_clients_pending on oauth_clients (registration_expires_at)
    where registration_expires_at is not null;

create table mcp_grant (
    id                uuid        primary key,
    user_id           uuid        not null references identity (id),
    client_id         text        not null,
    redirect_uri      text        not null,
    resource          text        not null,
    scope             text        not null,
    challenge         text        not null,
    code_hash         bytea       not null,
    code_expires_at   timestamptz not null,
    expires_at        timestamptz not null,
    access_hash       bytea,
    access_expires_at timestamptz,
    access_scope      text,
    refresh_hash      bytea,
    revoked           boolean     not null
);
create unique index mcp_grant_code   on mcp_grant (code_hash);
create unique index mcp_grant_access on mcp_grant (access_hash);
create index mcp_grant_expiry on mcp_grant (expires_at);

create table mcp_refresh_token (
    hash     bytea primary key,
    grant_id uuid  not null references mcp_grant (id) on delete cascade
);
create index mcp_refresh_grant on mcp_refresh_token (grant_id);
```

The five-minute authorization code binds the user, client, exact callback,
resource, scope and S256 challenge. Redemption locks the grant row, verifies
those bindings and issues an access token and a refresh token. The access
token lasts up to 15 minutes. The entire grant expires 30 days after
redemption. Refresh rotates both tokens under the same row lock. Every refresh
digest is retained until the grant expires so that reuse of an old refresh
token can revoke the whole family. Revocation also invalidates the current
access token. Each protected request checks the grant and the user's current
state and permissions.

The ordinary write sweep and each new consent remove up to twenty expired
grants. Deleting a grant removes its refresh digests. OAuth codes and tokens
are generated from 32 random bytes and stored only as SHA-256 digests.

## Machines

The first record of the product itself (`CONTEXT.md`, Machine).

```sql
create table machine (
    id          uuid          not null primary key,
    key         varchar(64)   not null,
    name        varchar(200)  not null,
    hostname    varchar(200),
    kind        text          not null check (kind in ('vps', 'dedicated', 'vm', 'local')),
    host_id     uuid          references machine (id),
    provider    varchar(64)   references provider (key),
    legacy_provider varchar(200),
    plan        varchar(200),
    location    varchar(200),
    os          varchar(200),
    arch        text          check (arch is null or arch in ('amd64', 'arm64')),
    cpu         varchar(200),
    memory      varchar(200),
    disk        varchar(200),
    ipv4        varchar(200),
    ipv6        varchar(200),
    private_ip  varchar(200),
    ssh         varchar(200),
    status      text          not null check (status in ('planned', 'active', 'retired')),
    measured_at timestamptz,
    avatar      text          check (avatar is null or avatar in ('monkey', …, 'gauge')),
    avatar_color text         check (avatar_color is null or avatar_color in ('brown', …, 'lavender')),
    description text          not null default '',
    created_by  uuid          not null references identity (id),
    created_at  timestamptz   not null,
    updated_by  uuid          not null references identity (id),
    updated_at  timestamptz   not null,
    deleted_at  timestamptz,
    deleted_by  uuid          references identity (id),

    check (host_id is null and kind <> 'vm' or kind = 'vm'),
    check (host_id is null or host_id <> id),
    check (kind <> 'vm' or provider is null)
);

create unique index machine_key  on machine (key);
create        index machine_host on machine (host_id);
create        index machine_provider on machine (provider);
```

**The key is the address and never changes.** `machine_key` holds it unique
across the instance — not per anything, because a machine has no parent
(`CONTEXT.md`, Key) — and it covers deleted rows, so a key stays spent for the
grace period. That a machine key is never reused *after* the purge is a rule of
deleting and is not yet held here.

**The picture is two words, not an image** (ADR 0021). `avatar` and
`avatar_color` hold a word of their closed set or nothing, and their
constraints list every word of the set — the configuration builds them from
the set itself, which is why the listing above is shortened. A machine without
them is shown with a picture derived from its key; that one is never stored.

**Hardware facts are text, `arch` excepted.** Machines are compared by eye and
never summed, and `2×512G NVMe ZFS mirror` is a truer description of a disk
than a number. `arch` is closed because it is the one hardware fact an agent
compares: the image it pulls depends on it. Every free-text fact is one line of
at most 200 characters — enough for a description, too little for a paragraph,
which is what `description` and the pages are for.

**`host_id` points at another machine; `provider` points at a provider key.**
Two rules are the column's: only a `vm` names a host, and no machine is its own
host. That a *longer* chain does not close on itself is the write path's — the
database cannot see it without walking — and it is walked before every write
that sets a host. A VM cannot store a direct provider. Its effective provider
is derived by following hosts. `legacy_provider` keeps the exact text the old
column held before the forward-only migration, even for a VM whose text
disagrees with its host. The migration derives deterministic, collision-free
keys by sorting the distinct nonblank values and adding numeric suffixes when
a normalized key is already used. Whitespace-only values remain as legacy text
without an assignment. The FK and the `provider` index hold direct assignments;
soft deleting a machine does not clear one.

**`measured_at` is the answer to the stale document** (VISION 2): a machine
nobody has looked at for a year says so itself.

`ipv4`, `ipv6` and `private_ip` are stored as the text of a parsed address, so
that what comes back out is what an address parser accepted going in.

```sql
create table machine_port (
    machine_id uuid not null references machine (id) on delete cascade,
    port       int  not null check (port between 1 and 65535),
    protocol   text not null check (protocol in ('tcp', 'udp')),
    scope      text not null check (scope in ('public', 'private', 'loopback', 'internal')),

    primary key (machine_id, port, protocol)
);
```

**The machine's own ports are a table**, for the reason an installation's are:
`protocol` and `scope` are closed sets like every other one in the model, and a
closed set is a column with a check constraint that lists the words. The two
tables are the same shape because it is the same field (`CONTEXT.md`, Port).
The primary key is what makes a port the same port — the number and the
transport — so a second row for `22/tcp` with another scope is a contradiction
the database refuses to hold.

**No row is not the same as no port.** A machine nobody keeps this for says
nothing about its ports, and the drift that reads it is not computed at all
(`docs/api.md`, Drift). The cascade is the one difference from `machine`'s own
foreign keys and matches `installation_port`: a port has no life without the row
it hangs on, and the soft delete leaves that row standing.

The ports are not in `machine.letters`, for the reason an installation's are
not: `22` inside the token `22/tcp` is not something anyone would find by typing
the number. A query that *is* a port number is looked up in this column instead
— see Searching.

## Providers

The named sources of external hosting (`CONTEXT.md`, Provider):

```sql
create table provider (
    id          uuid         not null primary key,
    key         varchar(64)  not null unique,
    name        varchar(200) not null,
    description text         not null default '',
    emblem      text         check (emblem is null or emblem in ('orbit', …, 'steps')),
    emblem_palette text      check (emblem_palette is null or emblem_palette in ('bauhaus', …, 'glacier')),
    created_by  uuid         not null references identity (id),
    created_at  timestamptz  not null,
    updated_by  uuid         not null references identity (id),
    updated_at  timestamptz  not null,
    deleted_at  timestamptz,
    deleted_by  uuid         references identity (id)
);

create unique index provider_key on provider (key);
```

The machine FK refuses a provider purge while any machine still carries its
key, even if the machine is deleted. The write path also refuses a provider
soft delete while it is in use. Provider keys stay in `assigned_key` after
their rows are purged. Key, name and description have `letters` and `search`
columns like other searchable records.

**The emblem is two words, not an image** (ADR 0022), held and constrained
exactly like a machine's picture: a word of each closed set or nothing, with
constraints the configuration builds from the sets. A provider without them is
shown with an emblem derived from its key; that one is never stored.

## Software

What an installation is an installation of (`CONTEXT.md`, Software). The word is
uncountable, so the table is `software` and the adapter over it is
`SoftwareRows` — there is no plural to name either of them with.

```sql
create table software (
    id          uuid          not null primary key,
    key         varchar(64)   not null,
    name        varchar(200)  not null,
    homepage    varchar(500),
    repository  varchar(500),
    image       varchar(500),
    description text          not null default '',
    created_by  uuid          not null references identity (id),
    created_at  timestamptz   not null,
    updated_by  uuid          not null references identity (id),
    updated_at  timestamptz   not null,
    deleted_at  timestamptz,
    deleted_by  uuid          references identity (id)
);

create unique index software_key on software (key);
```

**There is no version column, and there will not be one.** A software carries no
version — versions belong to deployments (VISION 7) — and a column repeating one
would be the second truth nobody keeps. `version` in a request body is
`unknown-field`, and the message says why.

**`image` is a container image name without a tag.** `caddy`,
`ghcr.io/datavisionzero/logaffe`. A `:tag` is refused rather than dropped,
because a caller who wrote one meant it, and what it meant belongs to a
deployment. A digest is refused for the same reason. `homepage` and `repository`
are absolute `http` or `https` addresses, checked where they are typed rather
than found broken by whoever clicks them.

`software_key` holds the key unique across the instance and is the order the
list is read in, and it covers deleted rows, so a key stays spent for the grace
period.

## Installations

One software installed once on one machine (`CONTEXT.md`, Installation), and two
of the three relationships the model builds — the third is the one it depends
on, `installation_depends_on` below.

```sql
create table installation (
    id          uuid          not null primary key,
    key         varchar(64)   not null,
    name        varchar(200)  not null,
    machine_id  uuid          not null references machine (id),
    software_id uuid          not null references software (id),
    environment text          not null check (environment in ('production', 'staging', 'development')),
    role        text          not null check (role in ('application', 'platform')),
    status      text          not null check (status in ('planned', 'active', 'retired')),
    urls        text[]        not null default '{}',
    ports       -- a table of its own, below
    depends_on  -- a table of its own, below
    path        varchar(500),
    data        varchar(500),
    secrets     -- a table of its own, below
    backup      text          not null check (backup in ('none', 'planned', 'active')),
    monitoring  text          not null check (monitoring in ('none', 'planned', 'external')),
    logging     text          not null check (logging in ('local', 'central')),
    description text          not null default '',
    created_by  uuid          not null references identity (id),
    created_at  timestamptz   not null,
    updated_by  uuid          not null references identity (id),
    updated_at  timestamptz   not null,
    deleted_at  timestamptz,
    deleted_by  uuid          references identity (id)
);

create unique index installation_key      on installation (key);
create        index installation_machine  on installation (machine_id);
create        index installation_software on installation (software_id);
```

**There is no `version` column and no `needed_by` column.** The first is
derived from the deployments; the second is the dependencies read from the other
end (ADR 0014). Both are `unknown-field` in a request body, and the message says
which of the two derivations applies.

**Two directories, and no constraint between them.** `path` is where the
installation lives — the directory it is deployed from and the one every file it
owns lies under — and `data` is where its persistent data lies: what a backup
has to take (ADR 0009). Both are absolute paths the write path checks and the
column only bounds, and neither is required to differ from the other: a host
that keeps configuration and state in one directory says the same thing twice,
and that is an answer rather than a contradiction.

**Six closed sets, six check constraints.** `environment` and `role` answer two
different questions — whom the installation serves, and what it is for the
machine — and the three decisions are columns rather than prose because "every
production installation without a backup" is a question the product answers in
one query. Every one of the eight filters on the list is an equality on one of
these columns or on one of the two foreign keys.

`installation_software` is read whenever a software is asked what still hangs on
it, which is what refuses its deletion.

`urls` is an array of text: nothing is read by it, and a join per URL would buy
nothing the row does not already say.

```sql
create table installation_port (
    installation_id uuid not null references installation (id) on delete cascade,
    port            int  not null check (port between 1 and 65535),
    protocol        text not null check (protocol in ('tcp', 'udp')),
    scope           text not null check (scope in ('public', 'private', 'loopback', 'internal')),

    primary key (installation_id, port, protocol)
);
```

```sql
create table installation_secret (
    installation_id uuid         not null
                    references installation (id) on delete cascade,
    name            varchar(200) not null,
    path            varchar(500),
    search          tsvector generated always as
        (to_tsvector('simple', name || ' ' || coalesce(path, ''))) stored,

    primary key (installation_id, name)
);

create index installation_secret_search
    on installation_secret using gin (search);
```

```sql
create table installation_depends_on (
    installation_id uuid not null
                    references installation (id) on delete cascade,
    depends_on_id   uuid not null references installation (id),

    primary key (installation_id, depends_on_id)
);

create index installation_depends_on_target
    on installation_depends_on (depends_on_id);
```

**The third relationship, and the only one that points back at this table**
(ADR 0014). It is a row and not a `text[]` of keys for the reason every other
relationship is a foreign key: an array names something the database cannot be
asked to hold on to, and the question the edge exists for — "which installations
depend on this one" — would be a scan rather than an index read. That index is
the reverse direction, which is the one a person asks in.

**The pair is the key**, because an installation depends on another one once.
There is no column for the key it names: a key is resolved where a shape or a
document is assembled, the way the machine and the software of an installation
are, and a second place to read it from would have to argue why it can never
disagree with the first.

**The target cascades nothing.** An installation others depend on is refused
deletion outright, and so is a machine carrying one that installations elsewhere
depend on, so nothing is ever swept out from under a dependent; the soft delete
leaves the row standing, which is what a restore needs. The purge deletes the
edges pointing at a row before it deletes the row, the way it clears a page's
anchor.

**A secret is a row for the reason a port is** (ADR 0011): it is two facts —
the name the installation needs it under, and the file on the machine its
value lies in — and an entry of a `text[]` holds one. The **name** is the
key, because an installation needs `POSTGRES_PASSWORD` once; `path` is
nullable, because a secret may be known before its place is decided. Neither
column ever holds a value: a name is one word, and a value with an `=` or a
space in it does not fit the shape.

The vector is on this row and not on the installation's, because a generated
column reads its own row and nothing else. That is what keeps both halves
searchable after the names left `installation.search`.

**A port is a row, not a string and not a document.** `protocol` and `scope` are
closed sets like every other one in the model, and a closed set is a column with
a check constraint that lists the words. The primary key is what makes a port
the same port — the number and the transport — so a second row for `443/tcp`
with another scope is a contradiction the database will not hold. The spelling
`443/tcp:public` is what a person reads and what a history row carries; it is a
rendering, and it is nowhere in the schema.

The cascade here is the only one in the file, and it is the hard delete's: these
rows are part of what an installation *is*, so when the purge finally removes
the installation row they go with it. A soft delete leaves them alone, because
it leaves the installation alone.

## Files

The text a machine runs with, kept next to the thing it belongs to
(`CONTEXT.md`, File), and the one place the history keeps **content**.

```sql
create table file (
    id              uuid         not null primary key,
    machine_id      uuid         references machine (id),
    installation_id uuid         references installation (id),
    path            varchar(500) not null,
    directory       varchar(500),
    created_by      uuid         not null references identity (id),
    created_at      timestamptz  not null,
    deleted_at      timestamptz,
    deleted_by      uuid         references identity (id),

    check (num_nonnulls(machine_id, installation_id) = 1),
    check (directory is null or machine_id is not null)
);

create unique index file_on_machine      on file (machine_id, path)      where machine_id is not null;
create unique index file_on_installation on file (installation_id, path) where installation_id is not null;

create table file_revision (
    file_id    uuid        not null references file (id) on delete cascade,
    revision   int         not null,
    content    text        not null,
    executable boolean     not null,
    by         uuid        not null references identity (id),
    at         timestamptz not null,

    primary key (file_id, revision)
);
```

**Exactly one owner**, and the check constraint is what says "exactly": a
systemd unit belongs to the machine, a Compose file to the installation, and
nothing belongs to both or to neither. A shared proxy's site fragment is no
exception: it lies under the proxy installation's path and is its file, and the
installation it fronts names it in its description
([ADR 0010](adr/0010-a-file-has-one-owner-and-what-else-it-concerns-is-prose.md)).
The two partial unique indexes are what makes `path` unique *per owner* and are
the order an owner's files are read in; they cover deleted rows, so a path stays
spent for the grace period.

**`directory` is where a machine's file lies on the machine**, absolute, and
the second check constraint is what keeps it a machine's alone: an installation
says once, in its own `path`, where all of its files lie, and a second answer
per file would be the one that drifts (ADR 0008). It is not `not null`, because
a machine file recorded before the column existed has no directory to invent —
the instance refuses a new one without it, and `ha files put --directory` fills
an old one in. It is on the file and not on the revision: moving a unit from one
root to another is a change the history names, and the content stays at the
revision it was at.

**Nothing on `file` says what the file contains.** The content, the mode bit,
the revision number, its size in bytes and who last wrote it are the newest
revision's, computed on read. A column repeating any of them would be the second
truth a write has to remember to refresh — the same rule the derived version
follows. The size in particular is counted off the newest revision's content in
bytes of UTF-8, the same count the megabyte cap is measured with, so that what a
list shows is the number a write is refused against.

**Every write is a revision, and every earlier content stays.** That is what
makes rolling back a Compose file possible, which is the whole reason files are
the exception to "a text records that it changed, not how". A write that changes
neither the content nor the mode bit makes no revision: a revision repeating its
predecessor byte for byte is not a version of the file, and `files sync` writing
the whole set would otherwise number the history up without saying anything.

The mode bit is on the revision rather than on the file, so that reading a
revision gives the file as it was — a script that was runnable stays runnable.

Content is UTF-8, capped at one megabyte, and refused rather than replaced when
it is not text: VISION 7 rules binary out, and a byte turned into a question
mark is a file that no longer runs.

**The refused paths are a rule of the Domain, not of a client.** `.env` and
every `.env.*` but `.env.example`; anything under `secrets/` at any depth; and
anything outside the owner's directory — a leading slash, a `..`, a `.`. The
list is in `FilePath` and nowhere else, because the API is as open as the CLI
is. `.envrc` is welcome: in the template it is one line and carries no value.

## Deployments

The record that an installation changed version (`CONTEXT.md`, Deployment), and
the source of the version it runs.

```sql
create table deployment (
    id              uuid          not null primary key,
    installation_id uuid          not null references installation (id),
    number          int           not null check (number >= 1),
    version         varchar(200)  not null,
    ref             varchar(500),
    at              timestamptz   not null,
    ticket          varchar(64),
    note            text          not null default '',
    created_by      uuid          not null references identity (id),   -- `by`
    created_at      timestamptz   not null,
    updated_by      uuid          not null references identity (id),
    updated_at      timestamptz   not null,
    deleted_at      timestamptz,
    deleted_by      uuid          references identity (id)
);

create unique index deployment_number on deployment (installation_id, number);
create        index deployment_when   on deployment (installation_id, at desc, number desc);
```

**There is no status column.** A deployment is recorded when it is done. A
rollback is a deployment to the previous version with a note that says so; an
attempt that changed nothing is a note or a ticket, not a row here. Every row is
a version that really ran.

**A deployment has no key.** The instance numbers it per installation, counted
from one, and `deployment_number` is what makes that number an address. The next
number counts past deleted rows too: an address is not handed out twice.

**`at` is when the version went live and may be set**, so that history can be
backfilled. `created_by` — `by` on the wire — is who *recorded* it, which for a
backfilled deployment is not necessarily who deployed. `deployment_when` is the
index everything derived reads by.

`ticket` stays a string: it is a planaffe key like `LOG-42`, a reference to the
other product and not a word of this model.

## Reports

What a machine said about itself at a moment (`CONTEXT.md`, Report). A sample
beside the record, never a field of it
([ADR 0015](adr/0015-a-machine-reports-and-the-record-stays-written.md)).

```sql
create table machine_report (
    id           uuid          not null primary key,
    machine_id   uuid          not null references machine (id),
    number       int           not null check (number >= 1),
    collected_at timestamptz   not null,
    received_at  timestamptz   not null,
    agent        varchar(64),
    body         jsonb         not null
);

create unique index machine_report_number on machine_report (machine_id, number);
create        index machine_report_when   on machine_report (machine_id, received_at desc);
```

**There is no `updated_at` and no `deleted_at`.** A report is never edited, so
there is no version for a guarded write to compare against; and it is reachable
only through its machine, so it needs no deletion of its own — a deleted
machine's reports are invisible for as long as the machine is, a restore brings
them back with it, and the purge takes them with the row. That is the one place
the deletion cascade does not stamp what it takes, and the reason is that
stamping a month of samples one at a time would buy nothing a join does not
already give.

**A report has no key.** The instance numbers it per machine, counted from one,
and `machine_report_number` is what makes that number an address. The next
number counts past swept rows too, so a number is never handed out twice.

**`collected_at` is the host's clock and `received_at` is the instance's.** The
order of reports and a machine's `last_seen` are read from `received_at` alone;
`collected_at` is kept as it came and trusted for nothing, and one far in the
future is stored rather than refused, because refusing it would deny a machine
with a wrong clock its sign of life.

**The body is `jsonb`**, and it holds the closed set of sections — `host`,
`memory`, `disks`, `containers`, `listening`, `updates`, `files` — plus `missing`, the
sections the collector could not determine, each with its reason. `jsonb` because the sections are
nested and optional and none of them is ever filtered or ordered by: a body is
read whole. That it is `jsonb` does not mean any JSON is accepted — the shape is
the Domain's, and the write path refuses a field the contract does not know, the
way every other request object is closed (`api.md`).

**Nothing derivable is in the body.** How many containers run of how many is
counted where it is read, not stored beside the list it can be counted from.
So is a machine's `reboot_required`: it is the latest report's
`updates.reboot_required`, read out of the same `jsonb` the `last_seen` is read
from, and it is nowhere a column of `machine`. **The `files` section is digests
and no content** — the comparison against `file_revision.content` is made on
read, and neither side is stored beside the other
([ADR 0017](adr/0017-a-machine-reports-digests-and-the-instance-compares.md)).

**A section added to the body needs no migration**, which is why `listening`,
`updates` and `files` each arrived without one. An older body simply has neither, and a
report that never carried a section is the same thing as a machine that could
not determine it: absent. That is the one thing a `jsonb` body buys that a
column per fact would not, and it is why the shape being closed is enforced on
the write path rather than by the table.

**Reports are swept after thirty days**, except the latest report of a machine,
which is kept however old it is (`operations.md`,
`HOSTINGAFFE_REPORT_RETENTION_DAYS`). The sweep runs in the purge at the end of
a write transaction, like everything else that is cleared away — and a report is
itself a write, so it runs once per arriving report and clears twenty for every
one that comes in.

## Machine tokens

The one key a machine may hold, which hands in a report for that machine and
reads nothing at all
([ADR 0016](adr/0016-a-machine-token-posts-one-report-and-reads-nothing.md)).

```sql
create table machine_token (
    id           uuid        not null primary key,
    machine_id   uuid        not null references machine (id),
    prefix       text        not null,
    secret_hash  bytea       not null,
    issued_by    uuid        not null references identity (id),
    issued_at    timestamptz not null,
    last_used_at timestamptz,
    revoked_at   timestamptz,
    revoked_by   uuid        references identity (id)
);

create unique index machine_token_machine     on machine_token (machine_id) where revoked_at is null;
create unique index machine_token_secret_hash on machine_token (secret_hash);
```

**It is not an identity**, so it is not in `identity` and not in `token`: no
user, no agent, no role, and nothing it does is attributed to a who. It sits
beside the machine because that is what it belongs to.

**What is stored of the secret is what is stored of every other one**: the
SHA-256 and the first eight characters, and `machine_token_secret_hash` is the
lookup authentication runs on. The secret itself appears once, in the answer to
the call that issued it.

**One live token per machine**, held by a partial unique index over the
unrevoked rows. A revoked row stays, so that "there was one, and who took it
back when" has an answer; rotating issues a new one and revokes the old in the
same move, and the cron on the host then fails visibly at its next run.

**`last_used_at` moves on every delivery** — one write per report per machine,
and the only way to see afterwards whether a token is still in use.

**It goes with its machine**, like a report and for the same reason.

## Pages

The instance's flat wiki, addressed by a slug rather than a key
([planaffe ADR 0021](https://github.com/datavisionzero/planaffe/blob/main/docs/adr/0021-a-pages-address-is-its-slug-not-a-key.md)).
A slug is one segment and carries no slash
([ADR 0003](adr/0003-a-pages-slug-is-one-segment-not-a-path.md)).

```sql
create table page (
    id              uuid   not null primary key,
    slug            text   not null,
    title           text   not null,
    kind            text   not null default 'note'
        check (kind in ('runbook', 'decision', 'note')),
    machine_id      uuid   references machine (id),
    installation_id uuid   references installation (id),
    body       text        not null default '',
    created_by uuid        not null references identity (id),
    created_at timestamptz not null,
    updated_by uuid        not null references identity (id),
    updated_at timestamptz not null,
    deleted_at timestamptz,
    deleted_by uuid        references identity (id),
    search     tsvector generated always as (to_tsvector('simple', title || ' ' || body)) stored
);

create unique index page_slug           on page (slug);
create        index page_on_machine      on page (machine_id)      where machine_id is not null;
create        index page_on_installation on page (installation_id) where installation_id is not null;
create        index page_search          on page using gin (search);
```

**`kind` says how a page is to be read, and nothing more**: no status, no
supersedes, no template enforced beyond it (VISION 7). Pages written before the
column existed are `note`, which is the kind that claims nothing, and the
default in the migration is what made them so.

**`attached_to` is one anchor or none**, and the check constraint says "one":
`machine_id` and `installation_id` are never both set. A page that hangs on
nothing belongs to the instance as a whole, which is a state the model has on
purpose. Neither foreign key cascades — a page does not follow its anchor into
deletion.

**The search is a column, not a job.** The wiki is flat because search replaces
the navigation a tree would have been (VISION 7), so the search has to be part
of the row. `simple` rather than a language configuration: the content is
German and English and code, and stemming one of them wrongly is worse than
stemming none. Every other searchable table carries the same column for the same
reason — see Searching, below.

`page_slug` is both the uniqueness and the order a flat wiki is listed in.

## Assigned keys

The reservation of a key given out (`CONTEXT.md`, Key). It normally lasts
forever; an explicit installation purge removes just that installation's
reservation ([ADR 0019](adr/0019-an-installation-key-can-be-released-explicitly.md)).

```sql
create table assigned_key (
    kind text        not null check (kind in ('machine', 'software', 'installation', 'provider')),
    key  varchar(64) not null,

    primary key (kind, key)
);
```

**Two columns, one question.** While a deleted row is in its grace period it
holds its own key and this table says nothing new; after the purge the row is
gone, and without something that remembers, the key would be free again. The
primary key over both columns enforces the reservation until the explicit
installation purge removes its row here. Machine, software and provider reservations
are never removed.

It is not a bin and not a second history. The history was the other candidate —
it survives the purge and names the key — but it is there to be read, no index
could hold a uniqueness rule over it, and the rule would have become a query
somebody forgets. The migration that created this table filled it from the rows
that were already there: the rule is not "from now on".

Nothing points at these rows and they point at nothing. The automatic purge
does not touch them.

## The history

Every change to something that has a history: who, when, which field, from what
to what (`CONTEXT.md`, History).

```sql
create table history (
    id         bigint      not null primary key generated always as identity,
    subject    text        not null
        check (subject in ('page', 'machine', 'software',
                           'installation', 'file', 'deployment')),
    subject_id uuid        not null,
    actor_id   uuid        not null references identity (id),
    at         timestamptz not null,
    field      text        not null,
    old_value  text,
    new_value  text,
    note       text
);

create index history_subject on history (subject, subject_id, id);
create index history_when    on history (at desc, id desc);
```

**A row names its subject rather than being a column of it.** One table for
every kind of subject, because the mechanism is the same for all of them and a
second copy would be the one that drifts. The pair carries **no foreign key**,
which is deliberate twice over: it points at more than one table, and a row is
meant to outlive what it describes — VISION 7 wants the history of a deleted
machine to still say that it existed and when it went. The purge therefore
leaves history rows where they are, and a row whose subject has been purged
points at an id nothing answers to.

**`generated always as identity`**: a caller cannot bring its own id, so the
order of the ids is the order the rows were written and nothing else. That is
what makes `order by id` the history's order.

**Two indexes, because there are two questions.** `history_subject` is
everything about one thing, in the order it was written, which is what a detail
screen asks. `history_when` is the other one: what happened lately, across every
subject, newest first (`api.md`, The history). That reading groups the rows of
one act — same subject, same actor, same `at`, same note — and mixes the
deployments in by time, which is why it walks the table by the moment and not by
the id: a deployment's `at` may be backfilled, and an order that is not the two
sides' shared one would interleave them wrongly.

**A list records what it became.** `urls`, `secrets` and `ports` write their
entries as one line, separated by commas; a port reads as `443/tcp:public`
there and a secret as `POSTGRES_PASSWORD@/opt/compose/logaffe/.env.runtime` —
a history row is text a person reads, which is exactly what those spellings
are for. `depends_on` writes the keys and writes **only** what it became: the
rows hold ids, the Domain resolves no keys, and a list that is always replaced
whole has its previous value in the previous row.

**A text records that it changed, not how.** A page's body and a machine's or a
software's description write a row with both values empty; the text itself is
one read away, and a history that carried every draft would be a second copy of
the wiki. Files are the exception the model makes, and they do not exist yet.

**The field names are the API's.** `status`, `measured_at`, `private_ip` — a
history row can be read beside the object without a translation table. `created`
and `deleted` are the two names that belong to no field.

## Idempotency

What a replayed write is answered from for 24 hours (`api.md`, Idempotency).
Not a Domain type: nothing the vision states is a rule about it, and it exists
only for the HTTP adapter.

```sql
create table idempotency (
    identity_id  uuid        not null references identity (id),
    key          text        not null,
    request_hash bytea       not null,
    status       smallint    not null,
    body         jsonb,
    created_at   timestamptz not null,

    primary key (identity_id, key)
);
```

The key is scoped to the identity that used it, so two agents cannot collide on
the same word. `request_hash` is what makes a repeat with a different body an
`idempotency-mismatch` rather than a wrong answer.

A successful credential issuance leaves a receipt with status 410 and a null
body. The receipt and the credential commit in the same transaction. The
upgrade scrubs credential responses in existing replay rows. Backups made
before the upgrade can still contain previously issued secrets.

## Searching

Every table something is looked for in carries a stored `tsvector` and a GIN
index over it, generated from its own row:

| table | column | what goes into it |
|---|---|---|
| `machine` | `search` | the key, the name and every text field, description included |
| `provider` | `search` | the key, name and description |
| `software` | `search` | the key, the name, the image, the two URLs, the description |
| `installation` | `search` | the key, the name, the two directories, the urls, the description |
| `installation_secret` | `search` | the secret's name and the file it lies in |
| `deployment` | `search` | the version, the ref, the ticket, the note |
| `file` | `search` | the path |
| `file_revision` | `search` | what that revision said |
| `page` | `search` | the title and the body |

**A generated column, never a trigger.** The same reason the page's has always
been one: a job that fills it is a second write that can be forgotten, and a
column that is part of the row cannot fall behind it.

```sql
alter table machine add column search tsvector
    generated always as (to_tsvector('simple', key || ' ' || name || ' ' || … )) stored;

create index machine_search on machine using gin (search);
```

**`simple` everywhere**, for the reason the page gives: the content is German and
English and code, and stemming one of them wrongly is worse than stemming none.

**One function, and the schema owns it.**

```sql
create function words(value text[]) returns text
    language sql immutable parallel safe returns null on null input
    return array_to_string(value, ' ');
```

Postgres marks `array_to_string` **stable** rather than immutable, and a
generated column takes only immutable expressions — while for a `text[]` and a
constant separator the result depends on nothing at all. Without it an
installation's `urls` would be the one field nobody could search for. It is the
only function in the schema.

**Ports are not in any of these columns.** They are rows of
`installation_port` and of `machine_port`, and `18502` inside the token
`18502/tcp` is not something anyone would find by typing the number. A query
that *is* a port number is looked up in those columns instead, which is what
makes VISION 5's own example answer — and what makes `22` find the machine SSH
is written down on. A machine its own fields already answered for is not listed
a second time for its ports: somebody asked where something was, and the same
machine twice is not two answers.

**And a path is one word, which is why there is a second index beside every
one of these.** `/srv/caddy/caddy.env` is a single token, so `/srv/caddy` matches
nothing — on a record of machines the wrong way round
([ADR 0012](adr/0012-a-path-is-found-by-its-letters-not-by-its-words.md)). A
query that is one word with a slash or a dot in it, three characters or longer,
is looked for as a fragment as well, with `ilike` through a `pg_trgm` index:

| table | column | |
|---|---|---|
| `machine` | `letters` | the same text `search` is made of |
| `provider` | `letters` | " |
| `software` | `letters` | " |
| `installation` | `letters` | " |
| `installation_secret` | `letters` | " |
| `deployment` | `letters` | " |
| `file` | `letters` | its directory and its path: the whole place it lies |
| `file_revision` | `content` | the column is the text already |
| `page` | `title`, `body` | one index each, and the hit says which answered |

```sql
alter table machine add column letters text
    generated always as (key || ' ' || name || ' ' || … ) stored;

create index machine_letters on machine using gin (letters gin_trgm_ops);
```

**One expression, two columns.** A generated column cannot read another
generated column, so `letters` and `search` are generated from the same
expression written once in the entity configuration — a field added to the row
reaches the words and the letters together or reaches neither. A surface that is
a text column already carries the trigram index on the column and copies
nothing, which is what keeps a file's content and a page's body from being
stored twice.

**A file is the one place where the words and the letters are different text.**
As a word a file is its `path` under its owner, typed the way it is spoken
about; as letters it is `directory` and `path` together — the absolute place a
machine's file lies, which no other column the search reads carries. So
`ha search /etc/caddy` finds the unit that lies there, and `ha search Caddyfile`
still finds it by its name.

**`pg_trgm` is the one extension the schema asks for.** It is *trusted*, so the
database owner creates it and no instance needs a superuser to migrate.

**A secret answers once.** Its row's vector is read with the rest, and an
installation whose own `search` already matched is not listed a second time for
it — the same installation twice is not two answers.

**A file is read at the revision it is at.** The query joins the revision whose
number is the highest for that file: what an older one said stopped being true
when the next was written.

**Deleted rows are not hits**, and neither is anything under a deleted owner —
a file of a deleted machine, a deployment of a deleted installation.

## What is derived rather than stored

Derived means **computed on read, at one place, never a column that a write has
to remember to refresh**.

**A file's content, mode bit, revision number and last author** are the newest
revision's. `file` holds who put the file there and where it sits; everything it
*says* is in `file_revision`.

**An installation's `version`** is the version of its latest deployment *by
`at`*, and a deployment's **`previous`** is the version of the deployment before
it in the same order. **`files`** are the revisions of the installation's files
that were current at that deployment's `at`, and empty for one backfilled to
before the first file was put.

All three are ordered by `at` and never by the order of recording — counting by
recording order moves the present every time somebody backfills the past, which
is the mistake VISION 7 names. `at` can repeat, so the number breaks the tie and
is the only thing that does.

**A machine's `last_seen`** is the `received_at` of its latest report, and
there is no column for it: a column would be one write away from disagreeing
with the reports it summarises, which is the reason `needed_by` is derived as
well. A machine that has never reported has none, and that is the ordinary state
of a machine on which no cron has been set up.

**The rule lives in one place**, `Derived`, and every read goes through it. That
is also why the deployment store hands back rows rather than an answer: a query
that said "the latest one" would be this rule written a second time, in SQL,
where nothing holds the two together.

## The purge

There is no scheduler. At the end of every write transaction, up to twenty rows
of each kind whose grace period has passed are removed, plus up to twenty
idempotency rows older than a day. The batch is small so that no request pays
for a backlog, and the floor is a floor: an instance nobody writes to keeps its
deleted rows longer. The write that would have paid for a scheduler does the
work instead.

**It runs from the leaves inward**: pages, then deployments and files, then
installations, then machines and software. Every step that removes a parent asks
that nothing still points at it, because the batch is capped and a child may be
waiting for the next write; what is left standing is picked up next time.

**A page loses its anchor here.** It does not follow a machine or an
installation into deletion — that is what keeps a restore able to bring the
whole picture back — but it cannot name one that is gone for good either, so the
purge sets `machine_id` and `installation_id` to null and the page becomes a
page of the instance.

**A device login is purged a day after it expired**, whatever became of it:
approved, refused or never answered, it is worth nothing ten minutes after it
was made, and the day's grace is so that somebody who ran `ha login` and walked
away still reads why it failed.

**Reports past the retention window go in the same stroke**, twenty at a time,
and never the latest of a machine (`operations.md`,
`HOSTINGAFFE_REPORT_RETENTION_DAYS`). That is not a deletion with a grace
period: a report is a sample and is simply older than what is kept.

**A machine's reports and its token go with it**, and not one at a time. Both
are reached only through the machine, so neither carries a `deleted_at`: they
are removed whole for every machine whose grace has passed, before the machine
row itself is taken. A month of samples is a few thousand narrow rows, and
leaving half of them behind would only hold the machine back for another write.

**The history is not purged, and neither are assigned keys by the automatic
sweep.** The history of a deleted machine still says that it existed and when
it went, and its key is never given out again. The separate, confirmed
installation purge removes its row and reservation together, or releases a
reservation whose row the sweep already removed. It keeps old history and
writes a key-naming purge event; while the installation row exists, it also
writes the purge in the machine's history.
