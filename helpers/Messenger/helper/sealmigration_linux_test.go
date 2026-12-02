package main

import (
	"bytes"
	"context"
	"crypto/aes"
	"crypto/cipher"
	"crypto/rand"
	"path/filepath"
	"testing"
)

// A Windows store copied onto the server holds cells sealed with DPAPI. The startup migration must leave them byte for
// byte rather than seal their ciphertext as if it were text, and a read refuses them.
func TestStartupMigrationLeavesWindowsSealsUntouched(t *testing.T) {
	ctx := context.Background()
	path := filepath.Join(t.TempDir(), "messages.db")
	kept, err := openMessageStore(ctx, path)
	backupMust(t, err)
	written := map[string][]byte{
		"plain":   []byte("Synthetic plaintext body"),
		"windows": append([]byte{'M', 'L', 'P', 1}, bytes.Repeat([]byte{7}, 40)...),
		"foreign": append(append([]byte{'X', 'Y', 'Z', 1}, dpapiBlobHeader...), bytes.Repeat([]byte{8}, 40)...),
	}
	at := int64(1000)
	for id, body := range written {
		backupMust(t, kept.rememberChecked(ctx, 7, id, 555, "placeholder", "", at))
		_, err = kept.db.ExecContext(ctx, `UPDATE encrypted_message SET body = ? WHERE id = ?`, body, id)
		backupMust(t, err)
		at++
	}
	backupMust(t, kept.db.Close())
	before := refusalsNow()
	kept, err = openMessageStore(ctx, path)
	backupMust(t, err)
	if got := refusalsNow().since(before); got != (refusalCounts{unknown: 2}) {
		t.Fatalf("the open counted %+v", got)
	}
	into := newStore()
	restored := kept.restore(ctx, into)
	backupMust(t, kept.db.Close())
	stored := storedBodies(t, path)
	if !bytes.Equal(stored["windows"], written["windows"]) || !bytes.Equal(stored["foreign"], written["foreign"]) {
		t.Fatal("the migration rewrote a foreign-sealed body")
	}
	if !bytes.HasPrefix(stored["plain"], protectedPrefix) {
		t.Fatal("the plaintext body was not sealed")
	}
	if restored != 1 || into.messages[7]["plain"] == nil || into.messages[7]["windows"] != nil || into.messages[7]["foreign"] != nil {
		t.Fatalf("the restore brought back %d messages, not only the plaintext one", restored)
	}
}

// A cell in the server's seal from before the rename (MSP 2, with its associated data), under this test run's key. The
// migration to MLS 1 ran on every store before #130 removed it, so such a cell is now a foreign seal.
func previousSealCell(t *testing.T, plain string) []byte {
	t.Helper()
	key, err := protectionKey()
	backupMust(t, err)
	defer clear(key)
	block, err := aes.NewCipher(key)
	backupMust(t, err)
	gcm, err := cipher.NewGCM(block)
	backupMust(t, err)
	nonce := make([]byte, gcm.NonceSize())
	_, err = rand.Read(nonce)
	backupMust(t, err)
	return gcm.Seal(append([]byte{'M', 'S', 'P', 2}, nonce...), nonce, []byte(plain), []byte("Messages server Messenger retained history v2"))
}

// Since #130 the startup migration no longer opens the server's seal from before the rename: a cell in it is left byte
// for byte, counted as a foreign seal, refused by a read and not restored, never taken for text and sealed again.
func TestStartupMigrationLeavesThePreviousServerSeal(t *testing.T) {
	ctx := context.Background()
	path := filepath.Join(t.TempDir(), "messages.db")
	kept, err := openMessageStore(ctx, path)
	backupMust(t, err)
	previous := previousSealCell(t, "Synthetic body in the previous seal")
	for i, id := range []string{"previous", "current"} {
		backupMust(t, kept.rememberChecked(ctx, 7, id, 555, "Synthetic current body", "", int64(1000+i)))
	}
	_, err = kept.db.ExecContext(ctx, `UPDATE encrypted_message SET body = ? WHERE id = 'previous'`, previous)
	backupMust(t, err)
	if _, err := unprotectLocal(previous); err == nil {
		t.Fatal("a read opened the previous seal")
	}
	backupMust(t, kept.db.Close())

	before := refusalsNow()
	kept, err = openMessageStore(ctx, path)
	backupMust(t, err)
	if got := refusalsNow().since(before); got != (refusalCounts{unknown: 1}) {
		t.Fatalf("the open counted %+v", got)
	}
	// A read meets it too, and counts it: the restore reads every kept body.
	beforeRead := refusalsNow()
	into := newStore()
	restored := kept.restore(ctx, into)
	if got := refusalsNow().since(beforeRead); got != (refusalCounts{unknown: 1}) {
		t.Fatalf("the restore counted %+v", got)
	}
	backupMust(t, kept.db.Close())
	if stored := storedBodies(t, path); !bytes.Equal(stored["previous"], previous) {
		t.Fatal("the migration rewrote a cell in the previous seal")
	}
	if restored != 1 || into.messages[7]["current"] == nil || into.messages[7]["previous"] != nil {
		t.Fatalf("the restore brought back %d messages, not only the current one", restored)
	}
}
