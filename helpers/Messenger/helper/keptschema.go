package main

import (
	"context"
	"database/sql"
	"errors"
	"fmt"
	"strings"
)

// The kept store's tables, each column declared once with its type, its default and how its cells are sealed. Creating
// the store, adding what an older store lacks, the startup migration that seals plaintext, and every read and write of
// a sealed cell (the live paths and the backup's export and import) follow from this table. Those rules were written
// out four times before (#175), and one mismatch, an empty card_text the migration sealed while every read left it
// unsealed, made nearly every start VACUUM the whole store.
//
// Stored data is the same as before the table existed: the same columns in the same order, the same seal forms. The C#
// reader (MessengerKeptHistory.cs) names the columns it reads itself: having it read this list would add a protocol
// between the two for no behavior.

// How a column's cells are kept.
type cellSeal int

const (
	// Ids, numbers and keys: never sealed, so they stay queryable.
	cellPlain cellSeal = iota
	// Sealed. An empty cell holds nothing to protect and reads as "": a column added to an older store defaults to it,
	// and the migration leaves it as it is.
	cellText
	// Sealed even when empty, and read back only sealed: an empty cell does not open.
	cellBytes
)

type keptColumn struct {
	name, decl string
	seal       cellSeal
	// Added to stores made before it, rather than present since the table was first made. Only such a column needs a
	// default, and only such a column is added by the migration.
	later bool
	// Run once, in the transaction that adds the column to an older store.
	onAdd string
}

type keptTable struct {
	name    string
	columns []keptColumn
	// A table constraint after the columns, such as a composite primary key.
	key string
}

var (
	keptMessages = keptTable{name: "encrypted_message", columns: []keptColumn{
		{name: "id", decl: "TEXT PRIMARY KEY"},
		{name: "thread", decl: "INTEGER NOT NULL"},
		{name: "sender", decl: "INTEGER NOT NULL"},
		{name: "body", decl: "TEXT NOT NULL", seal: cellText},
		{name: "at", decl: "INTEGER NOT NULL"},
		// Which message this one quoted.
		{name: "reply", decl: "TEXT NOT NULL DEFAULT ''", seal: cellText, later: true},
		{name: "ai_updated_at", decl: "INTEGER NOT NULL DEFAULT 0", later: true},
		{name: "edited_at", decl: "INTEGER NOT NULL DEFAULT 0", later: true},
		{name: "card_text", decl: "TEXT NOT NULL DEFAULT ''", seal: cellText, later: true},
		{name: "notice", decl: "INTEGER NOT NULL DEFAULT 0", later: true},
		// How many edits Facebook said an ordinary message's words carry, beside edited_at: with only the mark, a history
		// row from between two edits named one and put the older words back after a restart.
		{name: "edits", decl: "INTEGER NOT NULL DEFAULT 0", later: true},
		// The same archive also holds ordinary history, whose IDs cannot be sent as encrypted stanza IDs. Rows older than
		// the column lost provenance: encrypted IDs are decimal epoch IDs, and unknown legacy formats stay archived but
		// are not acknowledged on the encrypted connection until received with known provenance.
		{name: "encrypted", decl: "INTEGER NOT NULL DEFAULT 0", later: true,
			onAdd: `UPDATE encrypted_message SET encrypted = 1 WHERE id != '' AND id NOT GLOB '*[^0-9]*'`},
	}}
	// The files those messages carry. Not the file itself — the directions to it, which is all that arrives and all that
	// is needed to fetch it again later.
	keptMedia = keptTable{name: "encrypted_media", columns: []keptColumn{
		{name: "id", decl: "TEXT PRIMARY KEY"},
		{name: "message", decl: "TEXT NOT NULL"},
		{name: "thread", decl: "INTEGER NOT NULL"},
		{name: "name", decl: "TEXT NOT NULL", seal: cellText},
		{name: "mime", decl: "TEXT NOT NULL", seal: cellText},
		{name: "size", decl: "INTEGER NOT NULL"},
		{name: "width", decl: "INTEGER NOT NULL"},
		{name: "height", decl: "INTEGER NOT NULL"},
		{name: "video", decl: "INTEGER NOT NULL"},
		{name: "animated", decl: "INTEGER NOT NULL"},
		{name: "kind", decl: "TEXT NOT NULL", seal: cellText},
		{name: "transport", decl: "BLOB NOT NULL", seal: cellBytes},
		{name: "at", decl: "INTEGER NOT NULL"},
		// Where a shared reel or post leads.
		{name: "link", decl: "TEXT NOT NULL DEFAULT ''", seal: cellText, later: true},
	}}
	// The share's received schema too. An encrypted message is delivered only once, and retaining only the fields this
	// build understands would make a later decoder fix unable to recover its thumbnail or destination.
	keptShares = keptTable{name: "encrypted_share", columns: []keptColumn{
		{name: "message", decl: "TEXT PRIMARY KEY"},
		{name: "payload", decl: "BLOB NOT NULL", seal: cellBytes},
	}}
	// The attachments on ordinary messages. Keeping a message's text but not its pictures was the fault behind a day of
	// missing photos: a photo with no caption has neither, so it was filtered out of its conversation as an empty row and
	// disappeared. The url is kept with it, but urls expire — so it is a starting point, not a guarantee, and a fetch
	// that fails on one sends the conversation back to Facebook for a fresh one.
	keptAttachments = keptTable{name: "message_attachment", columns: []keptColumn{
		{name: "id", decl: "TEXT PRIMARY KEY"},
		{name: "message", decl: "TEXT NOT NULL"},
		{name: "thread", decl: "INTEGER NOT NULL"},
		{name: "name", decl: "TEXT NOT NULL", seal: cellText},
		{name: "mime", decl: "TEXT NOT NULL", seal: cellText},
		{name: "size", decl: "INTEGER NOT NULL"},
		{name: "width", decl: "INTEGER NOT NULL"},
		{name: "height", decl: "INTEGER NOT NULL"},
		{name: "video", decl: "INTEGER NOT NULL"},
		{name: "animated", decl: "INTEGER NOT NULL"},
		{name: "source", decl: "TEXT NOT NULL", seal: cellText},
		{name: "preview", decl: "TEXT NOT NULL", seal: cellText},
		{name: "playable", decl: "TEXT NOT NULL", seal: cellText},
		{name: "previewSource", decl: "TEXT NOT NULL", seal: cellText},
		// A shared link, the linked page's description, and the words on a shared card's button.
		{name: "link", decl: "TEXT NOT NULL DEFAULT ''", seal: cellText, later: true},
		{name: "description", decl: "TEXT NOT NULL DEFAULT ''", seal: cellText, later: true},
		{name: "actionTitle", decl: "TEXT NOT NULL DEFAULT ''", seal: cellText, later: true},
	}}
	// Reactions, which travel on the encrypted connection as messages of their own. Facebook delivers those once, so a
	// reaction not written down is gone at the next start even though its message is still there.
	keptReactions = keptTable{name: "encrypted_reaction", columns: []keptColumn{
		{name: "message", decl: "TEXT NOT NULL"},
		{name: "actor", decl: "INTEGER NOT NULL"},
		{name: "thread", decl: "INTEGER NOT NULL"},
		{name: "emoji", decl: "TEXT NOT NULL", seal: cellText},
	}, key: "PRIMARY KEY (message, actor)"}
	// Messages taken back, on this account's devices or by whoever sent them. Without this the stored copy puts them
	// back at the next start and a message deleted days ago reappears.
	keptDeletions = keptTable{name: "deleted_message", columns: []keptColumn{
		{name: "id", decl: "TEXT PRIMARY KEY"},
		{name: "thread", decl: "INTEGER NOT NULL"},
		{name: "at", decl: "INTEGER NOT NULL"},
	}}
	keptIdentities = keptTable{name: "thread_identity", columns: []keptColumn{
		{name: "thread", decl: "INTEGER PRIMARY KEY"},
		{name: "identity", decl: "BLOB NOT NULL", seal: cellBytes},
	}}
	keptMappings = keptTable{name: "thread_mapping", columns: []keptColumn{
		{name: "jid", decl: "INTEGER PRIMARY KEY"},
		{name: "thread", decl: "INTEGER NOT NULL"},
	}}
	keptContacts = keptTable{name: "thread_contact", columns: []keptColumn{
		{name: "id", decl: "INTEGER PRIMARY KEY"},
		{name: "name", decl: "TEXT NOT NULL", seal: cellText},
		{name: "picture", decl: "TEXT NOT NULL", seal: cellText},
	}}

	// In the order the store has always made them.
	keptTables = []*keptTable{&keptMessages, &keptMedia, &keptShares, &keptAttachments, &keptReactions, &keptDeletions,
		&keptIdentities, &keptMappings, &keptContacts}

	// What the store's plain tables and indexes beside them are. The indexes are what a deleted conversation's purge, a
	// taken-back message's forget and a backup import's deletions look rows up by; without them each was a scan of the
	// whole table, run under the store lock.
	keptExtras = []string{
		receiptWatermarkTable, receiptWaitingTable,
		`CREATE INDEX IF NOT EXISTS message_thread_at ON encrypted_message(thread, at)`,
		`CREATE INDEX IF NOT EXISTS media_thread_at ON encrypted_media(thread, at)`,
		`CREATE INDEX IF NOT EXISTS media_message ON encrypted_media(message)`,
		`CREATE INDEX IF NOT EXISTS attachment_message ON message_attachment(message)`,
	}
)

// Every sealed cell, by column. Named once here so a read or a write cannot pick another column's rule.
var (
	messageBody  = keptMessages.text("body")
	messageReply = keptMessages.text("reply")
	messageCard  = keptMessages.text("card_text")

	mediaName      = keptMedia.text("name")
	mediaMime      = keptMedia.text("mime")
	mediaKind      = keptMedia.text("kind")
	mediaTransport = keptMedia.bytes("transport")
	mediaLink      = keptMedia.text("link")

	sharePayload = keptShares.bytes("payload")

	attachmentName          = keptAttachments.text("name")
	attachmentMime          = keptAttachments.text("mime")
	attachmentSource        = keptAttachments.text("source")
	attachmentPreview       = keptAttachments.text("preview")
	attachmentPlayable      = keptAttachments.text("playable")
	attachmentPreviewSource = keptAttachments.text("previewSource")
	attachmentLink          = keptAttachments.text("link")
	attachmentDescription   = keptAttachments.text("description")
	attachmentActionTitle   = keptAttachments.text("actionTitle")

	reactionEmoji = keptReactions.text("emoji")

	threadIdentity = keptIdentities.bytes("identity")

	contactName    = keptContacts.text("name")
	contactPicture = keptContacts.text("picture")
)

// A sealed text column. A write always seals, "" included; a read answers "" for an empty cell without opening it.
type sealedText struct{ column string }

// A sealed bytes column: sealed even when empty, and an empty cell does not open.
type sealedBytes struct{ column string }

func (c sealedText) seal(value string) ([]byte, error)  { return protectString(value) }
func (c sealedText) open(cell []byte) (string, error)   { return unprotectString(cell) }
func (c sealedBytes) seal(value []byte) ([]byte, error) { return protectLocal(value) }
func (c sealedBytes) open(cell []byte) ([]byte, error)  { return unprotectLocal(cell) }

// Several text cells of one row, sealed or opened together in the order listed.
type sealedTexts []sealedText

// The text cells of a kept message, a kept attachment and an encrypted file's directions, in the order their statements
// list them.
var (
	messageTexts    = sealedTexts{messageBody, messageReply, messageCard}
	attachmentTexts = sealedTexts{attachmentName, attachmentMime, attachmentSource, attachmentPreview, attachmentPlayable,
		attachmentPreviewSource, attachmentLink, attachmentDescription, attachmentActionTitle}
	mediaTexts = sealedTexts{mediaName, mediaMime, mediaKind, mediaLink}
)

func (c sealedTexts) seal(values ...string) ([][]byte, error) {
	if len(values) != len(c) {
		panic("kept cells sealed against another column list")
	}
	sealed := make([][]byte, len(values))
	for index, value := range values {
		cell, err := c[index].seal(value)
		if err != nil {
			return nil, err
		}
		sealed[index] = cell
	}
	return sealed, nil
}

// Every cell opened, or why one did not. Each is tried even after one fails, so the refusal and unseal counts say what
// the row holds and not only its first bad cell.
func (c sealedTexts) open(cells ...[]byte) ([]string, error) {
	if len(cells) != len(c) {
		panic("kept cells opened against another column list")
	}
	plain := make([]string, len(cells))
	errs := make([]error, len(cells))
	for index, cell := range cells {
		plain[index], errs[index] = c[index].open(cell)
	}
	if err := errors.Join(errs...); err != nil {
		return nil, err
	}
	return plain, nil
}

func (t *keptTable) text(name string) sealedText {
	t.sealed(name, cellText)
	return sealedText{t.name + "." + name}
}

func (t *keptTable) bytes(name string) sealedBytes {
	t.sealed(name, cellBytes)
	return sealedBytes{t.name + "." + name}
}

// A handle named against the wrong rule, or a column the table does not have, is a mistake in this file: it stops the
// helper at its start and every test, before any cell is read by the wrong rule.
func (t *keptTable) sealed(name string, seal cellSeal) {
	for _, column := range t.columns {
		if column.name == name {
			if column.seal != seal {
				panic(fmt.Sprintf("kept column %s.%s is not sealed that way", t.name, name))
			}
			return
		}
	}
	panic(fmt.Sprintf("kept table %s has no column %s", t.name, name))
}

func (t *keptTable) create() string {
	parts := make([]string, 0, len(t.columns)+1)
	for _, column := range t.columns {
		parts = append(parts, column.name+" "+column.decl)
	}
	if t.key != "" {
		parts = append(parts, t.key)
	}
	return "CREATE TABLE IF NOT EXISTS " + t.name + " (\n\t" + strings.Join(parts, ",\n\t") + "\n)"
}

// Each table made, and each column an older store lacks added, with what adding it has to do to the rows already there.
func ensureKeptSchema(ctx context.Context, db *sql.DB) error {
	for _, table := range keptTables {
		if _, err := db.ExecContext(ctx, table.create()); err != nil {
			return err
		}
		present, err := keptColumnNames(ctx, db, table.name)
		if err != nil {
			return err
		}
		for _, column := range table.columns {
			// A column the table was first made with is never added: a store without it is not one any build made.
			if present[strings.ToLower(column.name)] || !column.later {
				continue
			}
			if err := addKeptColumn(ctx, db, table.name, column); err != nil {
				return err
			}
		}
	}
	for _, statement := range keptExtras {
		if _, err := db.ExecContext(ctx, statement); err != nil {
			return err
		}
	}
	return nil
}

func keptColumnNames(ctx context.Context, db *sql.DB, table string) (map[string]bool, error) {
	rows, err := db.QueryContext(ctx, `SELECT name FROM pragma_table_info(?)`, table)
	if err != nil {
		return nil, err
	}
	present := map[string]bool{}
	for rows.Next() {
		var name string
		if err := rows.Scan(&name); err != nil {
			rows.Close()
			return nil, err
		}
		// SQLite matches column names without regard to case, so a column the store spells otherwise is still there.
		present[strings.ToLower(name)] = true
	}
	return present, closeRows(rows)
}

func addKeptColumn(ctx context.Context, db *sql.DB, table string, column keptColumn) error {
	tx, err := db.BeginTx(ctx, nil)
	if err != nil {
		return err
	}
	defer tx.Rollback()
	if _, err := tx.ExecContext(ctx, `ALTER TABLE `+table+` ADD COLUMN `+column.name+` `+column.decl); err != nil {
		return err
	}
	if column.onAdd != "" {
		if _, err := tx.ExecContext(ctx, column.onAdd); err != nil {
			return err
		}
	}
	return tx.Commit()
}
