package main

import (
	"context"
	"database/sql"
	"fmt"
	"os"
	"path/filepath"
	"reflect"
	"slices"
	"sort"
	"strings"
	"testing"
)

// Which columns are sealed, and which of them seal an empty cell, as every build since #130 has kept them. Written out
// here rather than read from keptschema.go, so a change to the table that would change stored data fails this test.
var (
	sealedColumnsToday = []string{
		"encrypted_media.kind", "encrypted_media.link", "encrypted_media.mime", "encrypted_media.name", "encrypted_media.transport",
		"encrypted_message.body", "encrypted_message.card_text", "encrypted_message.reply",
		"encrypted_reaction.emoji",
		"encrypted_share.payload",
		"message_attachment.actionTitle", "message_attachment.description", "message_attachment.link", "message_attachment.mime",
		"message_attachment.name", "message_attachment.playable", "message_attachment.preview", "message_attachment.previewSource",
		"message_attachment.source",
		"thread_contact.name", "thread_contact.picture",
		"thread_identity.identity",
	}
	sealsEmptyToday = []string{"encrypted_media.transport", "encrypted_share.payload", "thread_identity.identity"}
	// The order a fresh store has always made these columns in: created, then added one by one.
	freshOrderToday = map[string]string{
		"encrypted_message":  "id thread sender body at reply ai_updated_at edited_at card_text notice edits encrypted",
		"encrypted_media":    "id message thread name mime size width height video animated kind transport at link",
		"message_attachment": "id message thread name mime size width height video animated source preview playable previewSource link description actionTitle",
	}
)

// A table's column names in order, from its shape.
func shapeOrder(shape []string) string {
	names := make([]string, len(shape))
	for index, column := range shape {
		names[index] = strings.Fields(column)[0]
	}
	return strings.Join(names, " ")
}

func sortedShape(shape map[string][]string) map[string][]string {
	sorted := map[string][]string{}
	for table, columns := range shape {
		lowered := make([]string, len(columns))
		for index, column := range columns {
			lowered[index] = strings.ToLower(column)
		}
		sorted[table] = slices.Sorted(slices.Values(lowered))
	}
	return sorted
}

func TestKeptStoreFreshColumnOrderIsTodays(t *testing.T) {
	shape := freshKeptShape(t)
	for table, order := range freshOrderToday {
		if got := shapeOrder(shape[table]); got != order {
			t.Fatalf("a fresh %s is\n%s\nnot\n%s", table, got, order)
		}
	}
}

// Each table's columns as SQLite reports them: name, type, not null, default and key position, in order.
func keptShape(t *testing.T, db *sql.DB) map[string][]string {
	t.Helper()
	shape := map[string][]string{}
	for _, table := range keptTables {
		rows, err := db.Query(`SELECT name, type, "notnull", COALESCE(dflt_value, ''), pk FROM pragma_table_info(?)`, table.name)
		backupMust(t, err)
		for rows.Next() {
			var name, kind, fallback string
			var notNull, pk int
			backupMust(t, rows.Scan(&name, &kind, &notNull, &fallback, &pk))
			shape[table.name] = append(shape[table.name], fmt.Sprintf("%s %s notnull=%d default=%s pk=%d", name, kind, notNull, fallback, pk))
		}
		backupMust(t, closeRows(rows))
	}
	return shape
}

func freshKeptShape(t *testing.T) map[string][]string {
	t.Helper()
	store, err := openMessageStore(context.Background(), filepath.Join(t.TempDir(), "messages.db"))
	backupMust(t, err)
	defer store.db.Close()
	return keptShape(t, store.db)
}

// Every earlier shape of the store, made the way those builds made it and holding plaintext, opens to today's columns
// (each column in the place an upgrade has always left it)
// with today's seal forms: plaintext sealed, an empty cell of an added text column left empty, provenance recovered
// for the rows older than the encrypted column, and nothing lost on the way.
func TestKeptStoreOpensEachEarlierShapeToTodaysColumns(t *testing.T) {
	ctx := context.Background()
	want := freshKeptShape(t)
	firstAttachments := `CREATE TABLE message_attachment (id TEXT PRIMARY KEY, message TEXT NOT NULL, thread INTEGER NOT NULL, name TEXT NOT NULL,
		mime TEXT NOT NULL, size INTEGER NOT NULL, width INTEGER NOT NULL, height INTEGER NOT NULL, video INTEGER NOT NULL,
		animated INTEGER NOT NULL, source TEXT NOT NULL, preview TEXT NOT NULL, playable TEXT NOT NULL, previewSource TEXT NOT NULL)`
	firstMedia := `CREATE TABLE encrypted_media (id TEXT PRIMARY KEY, message TEXT NOT NULL, thread INTEGER NOT NULL, name TEXT NOT NULL,
		mime TEXT NOT NULL, size INTEGER NOT NULL, width INTEGER NOT NULL, height INTEGER NOT NULL, video INTEGER NOT NULL,
		animated INTEGER NOT NULL, kind TEXT NOT NULL, transport BLOB NOT NULL, at INTEGER NOT NULL)`
	// Where encrypted_message's columns end up, by shape: an upgrade appends what a store lacks and moves nothing.
	orders := map[string]string{
		"first":     freshOrderToday["encrypted_message"],
		"between":   freshOrderToday["encrypted_message"],
		"spelled":   "id thread sender body at REPLY ai_updated_at edited_at card_text notice edits encrypted",
		"september": "id thread sender body at reply encrypted ai_updated_at edited_at card_text notice edits",
	}
	shapes := map[string][]string{
		// A store whose added column is spelled in capitals: SQLite takes it for the same column.
		"spelled": {
			`CREATE TABLE encrypted_message (id TEXT PRIMARY KEY, thread INTEGER NOT NULL, sender INTEGER NOT NULL, body TEXT NOT NULL,
				at INTEGER NOT NULL, REPLY TEXT NOT NULL DEFAULT '')`, firstMedia, firstAttachments,
		},
		// As the September 2026 builds left it: replies, then provenance, before any of the later columns.
		"september": {
			`CREATE TABLE encrypted_message (id TEXT PRIMARY KEY, thread INTEGER NOT NULL, sender INTEGER NOT NULL, body TEXT NOT NULL,
				at INTEGER NOT NULL, reply TEXT NOT NULL DEFAULT '', encrypted INTEGER NOT NULL DEFAULT 0)`, firstMedia, firstAttachments,
		},
		"first": {
			`CREATE TABLE encrypted_message (id TEXT PRIMARY KEY, thread INTEGER NOT NULL, sender INTEGER NOT NULL, body TEXT NOT NULL, at INTEGER NOT NULL)`,
			`CREATE TABLE encrypted_media (id TEXT PRIMARY KEY, message TEXT NOT NULL, thread INTEGER NOT NULL, name TEXT NOT NULL,
				mime TEXT NOT NULL, size INTEGER NOT NULL, width INTEGER NOT NULL, height INTEGER NOT NULL, video INTEGER NOT NULL,
				animated INTEGER NOT NULL, kind TEXT NOT NULL, transport BLOB NOT NULL, at INTEGER NOT NULL)`,
			`CREATE TABLE message_attachment (id TEXT PRIMARY KEY, message TEXT NOT NULL, thread INTEGER NOT NULL, name TEXT NOT NULL,
				mime TEXT NOT NULL, size INTEGER NOT NULL, width INTEGER NOT NULL, height INTEGER NOT NULL, video INTEGER NOT NULL,
				animated INTEGER NOT NULL, source TEXT NOT NULL, preview TEXT NOT NULL, playable TEXT NOT NULL, previewSource TEXT NOT NULL)`,
		},
		// Replies, the edit marks and shared links arrived, but not yet provenance, cards, notices or descriptions.
		"between": {
			`CREATE TABLE encrypted_message (id TEXT PRIMARY KEY, thread INTEGER NOT NULL, sender INTEGER NOT NULL, body TEXT NOT NULL,
				at INTEGER NOT NULL, reply TEXT NOT NULL DEFAULT '', ai_updated_at INTEGER NOT NULL DEFAULT 0, edited_at INTEGER NOT NULL DEFAULT 0)`,
			`CREATE TABLE encrypted_media (id TEXT PRIMARY KEY, message TEXT NOT NULL, thread INTEGER NOT NULL, name TEXT NOT NULL,
				mime TEXT NOT NULL, size INTEGER NOT NULL, width INTEGER NOT NULL, height INTEGER NOT NULL, video INTEGER NOT NULL,
				animated INTEGER NOT NULL, kind TEXT NOT NULL, transport BLOB NOT NULL, at INTEGER NOT NULL, link TEXT NOT NULL DEFAULT '')`,
			`CREATE TABLE message_attachment (id TEXT PRIMARY KEY, message TEXT NOT NULL, thread INTEGER NOT NULL, name TEXT NOT NULL,
				mime TEXT NOT NULL, size INTEGER NOT NULL, width INTEGER NOT NULL, height INTEGER NOT NULL, video INTEGER NOT NULL,
				animated INTEGER NOT NULL, source TEXT NOT NULL, preview TEXT NOT NULL, playable TEXT NOT NULL, previewSource TEXT NOT NULL,
				link TEXT NOT NULL DEFAULT '')`,
		},
	}
	for name, statements := range shapes {
		t.Run(name, func(t *testing.T) {
			path := filepath.Join(t.TempDir(), "messages.db")
			old, err := sql.Open("sqlite", sqliteFile(path, ""))
			backupMust(t, err)
			for _, statement := range append(statements,
				`INSERT INTO encrypted_message (id, thread, sender, body, at) VALUES ('1700000000001', 7, 42, 'synthetic encrypted body', 1600)`,
				`INSERT INTO encrypted_message (id, thread, sender, body, at) VALUES ('mid.synthetic', 8, 42, 'synthetic ordinary body', 1700)`,
				`INSERT INTO encrypted_media (id, message, thread, name, mime, size, width, height, video, animated, kind, transport, at)
					VALUES ('media-1', '1700000000001', 7, 'synthetic.jpg', 'image/jpeg', 9, 4, 3, 0, 0, 'image', X'01020304', 1600)`,
				`INSERT INTO message_attachment (id, message, thread, name, mime, size, width, height, video, animated, source, preview, playable, previewSource)
					VALUES ('att-1', 'mid.synthetic', 8, 'synthetic file', 'image/png', 9, 4, 3, 0, 0, 'https://example.test/synthetic.png', '', '', '')`,
			) {
				if _, err := old.Exec(statement); err != nil {
					t.Fatalf("%v: %s", err, statement)
				}
			}
			backupMust(t, old.Close())

			store, err := openMessageStore(ctx, path)
			backupMust(t, err)
			defer store.db.Close()
			got := keptShape(t, store.db)
			if !reflect.DeepEqual(sortedShape(got), sortedShape(want)) {
				t.Fatalf("the %s shape opened to\n%v\nnot today's\n%v", name, got, want)
			}
			if order := shapeOrder(got["encrypted_message"]); order != orders[name] {
				t.Fatalf("the %s shape's messages opened as\n%s\nnot\n%s", name, order, orders[name])
			}
			// Provenance is recovered only where the column is added; a store that has it already keeps what it says.
			for id, encrypted := range map[string]int{"1700000000001": map[bool]int{true: 1}[name != "september"], "mid.synthetic": 0} {
				var got int
				backupMust(t, store.db.QueryRow(`SELECT encrypted FROM encrypted_message WHERE id = ?`, id).Scan(&got))
				if got != encrypted {
					t.Fatalf("%s opened with encrypted=%d", id, got)
				}
			}
			var card, attachmentLink []byte
			backupMust(t, store.db.QueryRow(`SELECT card_text FROM encrypted_message WHERE id = 'mid.synthetic'`).Scan(&card))
			backupMust(t, store.db.QueryRow(`SELECT link FROM message_attachment WHERE id = 'att-1'`).Scan(&attachmentLink))
			if len(card) != 0 || len(attachmentLink) != 0 {
				t.Fatal("an added text column's empty default was sealed")
			}
			restored := newStore()
			store.restore(ctx, restored)
			for thread, id := range map[int64]string{7: "1700000000001", 8: "mid.synthetic"} {
				if _, body, _, _, ok := restored.rawMessage(thread, id); !ok || !strings.HasPrefix(body, "synthetic") {
					t.Fatalf("%s did not open after the migration", id)
				}
			}
			items, _ := restored.attachmentsOf("mid.synthetic")
			if len(items) != 1 || items[0].source != "https://example.test/synthetic.png" {
				t.Fatal("the attachment did not open after the migration")
			}
			raw, err := os.ReadFile(path)
			backupMust(t, err)
			if strings.Contains(string(raw), "synthetic encrypted body") {
				t.Fatal("plaintext survived the migration")
			}
		})
	}
}

// Every TEXT or BLOB cell of every table, written as plaintext and as an empty cell, comes out of a start sealed
// exactly as today: the sealed columns sealed, the empty cells of only three columns sealed, and every id left plain.
func TestKeptStoreSealsTheColumnsAndEmptyCellsItAlwaysHas(t *testing.T) {
	ctx := context.Background()
	path := filepath.Join(t.TempDir(), "messages.db")
	store, err := openMessageStore(ctx, path)
	backupMust(t, err)
	for _, filled := range []bool{true, false} {
		for _, table := range keptTables {
			columns := make([]string, 0, len(table.columns))
			values := make([]any, 0, len(table.columns))
			for index, column := range table.columns {
				columns = append(columns, column.name)
				switch {
				case strings.HasPrefix(column.decl, "INTEGER"):
					values = append(values, index+1+map[bool]int{true: 100}[filled])
				case filled || column.seal == cellPlain:
					values = append(values, fmt.Sprintf("synthetic %s %v", column.name, filled))
				default:
					values = append(values, "")
				}
			}
			marks := strings.TrimSuffix(strings.Repeat("?,", len(columns)), ",")
			if _, err := store.db.Exec(`INSERT INTO `+table.name+` (`+strings.Join(columns, ",")+`) VALUES (`+marks+`)`, values...); err != nil {
				t.Fatalf("%s: %v", table.name, err)
			}
		}
	}
	backupMust(t, store.db.Close())
	store, err = openMessageStore(ctx, path)
	backupMust(t, err)
	defer store.db.Close()
	var sealed, sealsEmpty []string
	for _, table := range keptTables {
		for _, column := range table.columns {
			if strings.HasPrefix(column.decl, "INTEGER") {
				continue
			}
			rows, err := store.db.Query(`SELECT typeof(` + column.name + `), ` + column.name + ` FROM ` + table.name)
			backupMust(t, err)
			for rows.Next() {
				var storage string
				var cell []byte
				backupMust(t, rows.Scan(&storage, &cell))
				own := storage == "blob" && sealForm(cell) == sealOwn
				name := table.name + "." + column.name
				if own {
					if !slices.Contains(sealed, name) {
						sealed = append(sealed, name)
					}
					opened, err := unprotectLocal(cell)
					backupMust(t, err)
					if len(opened) == 0 && !slices.Contains(sealsEmpty, name) {
						sealsEmpty = append(sealsEmpty, name)
					}
				}
			}
			backupMust(t, closeRows(rows))
		}
	}
	sort.Strings(sealed)
	sort.Strings(sealsEmpty)
	if !reflect.DeepEqual(sealed, sealedColumnsToday) {
		t.Fatalf("a start sealed\n%v\nnot\n%v", sealed, sealedColumnsToday)
	}
	if !reflect.DeepEqual(sealsEmpty, sealsEmptyToday) {
		t.Fatalf("a start sealed the empty cells of\n%v\nnot\n%v", sealsEmpty, sealsEmptyToday)
	}
}

// A store every live path has written to (each table, empty replies and an empty body among them) owes nothing at its
// next start: no cell to seal, no rebuild, no VACUUM.
func TestKeptStoreUpToDateOwesNoRebuild(t *testing.T) {
	ctx := context.Background()
	logFile := filepath.Join(t.TempDir(), "helper.log")
	t.Setenv("MESSAGELINK_MESSENGER_LOG", logFile)
	openLog()
	defer closeLog()
	source, _ := backupAdapter(t, t.TempDir(), backupViewer)
	seedBackupSource(t, source)
	path := source.kept.path
	backupMust(t, source.kept.db.Close())

	rebuild := keptVacuum
	defer func() { keptVacuum = rebuild }()
	rebuilds := 0
	keptVacuum = func(ctx context.Context, db *sql.DB) error {
		rebuilds++
		return rebuild(ctx, db)
	}
	store, err := openMessageStore(ctx, path)
	backupMust(t, err)
	defer store.db.Close()
	if rebuilds != 0 || vacuumOwed(t, store) != 0 {
		t.Fatalf("an up-to-date store was rebuilt %d times at its start", rebuilds)
	}
	closeLog()
	log, err := os.ReadFile(logFile)
	backupMust(t, err)
	lines := strings.Split(strings.TrimSpace(string(log)), "\n")
	var last string
	for _, line := range lines {
		if strings.Contains(line, "kept store protect ") {
			last = line
		}
	}
	if !strings.Contains(last, "kept store protect sealed=0 ") || !strings.Contains(last, " vacuum=false ") || !strings.Contains(last, " foreign=0") {
		t.Fatalf("the start on an up-to-date store logged %q", last)
	}
}

// A row whose body does not open still has its other cells opened, so a restore's unseal and refusal counts say what
// the row holds, as they did before the column table, and not only its first bad cell.
func TestKeptRowOpensEveryCellWhenOneFails(t *testing.T) {
	ctx := context.Background()
	store, err := openMessageStore(ctx, filepath.Join(t.TempDir(), "messages.db"))
	backupMust(t, err)
	defer store.db.Close()
	backupMust(t, store.rememberChecked(ctx, 7, "kept", 42, "synthetic body", "", 1700))
	foreign := append([]byte("NBP\x01"), []byte("synthetic retired seal")...)
	_, err = store.db.Exec(`UPDATE encrypted_message SET body = ? WHERE id = 'kept'`, foreign)
	backupMust(t, err)
	before := unsealedCells.Load()
	restored := newStore()
	store.restore(ctx, restored)
	if _, _, _, _, ok := restored.rawMessage(7, "kept"); ok {
		t.Fatal("a row whose body does not open was restored")
	}
	if opened := unsealedCells.Load() - before; opened != 1 {
		t.Fatalf("the row's sealed empty reply was opened %d times, not once", opened)
	}
}
