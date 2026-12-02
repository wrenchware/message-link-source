package main

import (
	"slices"
	"sort"
	"strconv"
	"strings"

	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

type shareMessageKey struct {
	thread  int64
	message string
}

type shareRowKey struct {
	fbid  string
	index int64
}

type shareCTAKey struct {
	shareRowKey
	id int64
}

// Retain partial rows so a CTA or picture arriving later updates the same message. Items have their own MessageId
// (attachments.go index 4) and ThreadKey (index 2). Upstream does not define an item-to-container join; requiring an
// item FBID to match a container (or our synthesized container ID) is unnecessary and loses otherwise complete items.
type shareRows struct {
	items      map[shareRowKey]*table.LSInsertAttachmentItem
	containers map[shareRowKey]*table.LSInsertXmaAttachment
	ctas       map[shareCTAKey]*table.LSInsertAttachmentCta
}

type shareThumbnail struct {
	*attachment
	legacyID string
}

// Call with the store lock held. Logs contain only presence, counts and one-way tags, including whether the actual
// container FBID was present; earlier diagnostics could not answer that question.
func (s *store) applyShares(tbl *table.LSTable, note, card func(int64, string)) {
	dirty := map[shareMessageKey]*shareRows{}
	rowsFor := func(thread int64, message string) *shareRows {
		key := shareMessageKey{thread, message}
		rows := s.shares[key]
		if rows == nil {
			rows = &shareRows{items: map[shareRowKey]*table.LSInsertAttachmentItem{},
				containers: map[shareRowKey]*table.LSInsertXmaAttachment{}, ctas: map[shareCTAKey]*table.LSInsertAttachmentCta{}}
			s.shares[key] = rows
		}
		dirty[key] = rows
		return rows
	}
	// Attachment rows may precede their message. Reassemble retained cards when the body row arrives later.
	for _, row := range tbl.LSInsertMessage {
		key := shareMessageKey{row.ThreadKey, row.MessageId}
		if rows := s.shares[key]; rows != nil {
			dirty[key] = rows
		}
	}
	for _, row := range tbl.LSUpsertMessage {
		key := shareMessageKey{row.ThreadKey, row.MessageId}
		if rows := s.shares[key]; rows != nil {
			dirty[key] = rows
		}
	}
	for _, row := range tbl.LSInsertXmaAttachment {
		if row.PlayableUrl != "" {
			continue
		}
		logf("share container chat=%s message=%s fbid=%v attachment=%s index=%d preview=%v fallback=%v large=%v image=%v action=%v cta=%v unknown=%d",
			tag(row.ThreadKey), tagOf(row.MessageId), row.AttachmentFbid != "", tagOf(row.AttachmentFbid), row.AttachmentIndex,
			row.PreviewUrl != "", row.PreviewUrlFallback != "", row.PreviewUrlLarge != "", row.ImageUrl != "" || row.ImageUrlFallback != "",
			row.ActionUrl != "", row.DefaultCtaId != 0 || row.AttachmentCta1Id != 0, len(row.Unrecognized))
		if row.MessageId == "" {
			continue
		}
		logf("share text shape connection=lightspeed id=%s kind=container title=%v picture=%v playable=%v",
			tagOf(row.MessageId), strings.TrimSpace(row.TitleText) != "",
			firstOf(row.PreviewUrl, row.PreviewUrlFallback, row.PreviewUrlLarge, row.ImageUrl, row.ImageUrlFallback) != "", row.PlayableUrl != "")
		rows := rowsFor(row.ThreadKey, row.MessageId)
		key := shareRowKey{row.AttachmentFbid, row.AttachmentIndex}
		merged := *row
		if previous := rows.containers[key]; previous != nil {
			merged.TitleText = firstOf(row.TitleText, previous.TitleText)
		}
		rows.containers[key] = &merged
	}
	for _, row := range tbl.LSInsertAttachmentItem {
		logf("share item chat=%s message=%s fbid=%v attachment=%s index=%d preview=%v fallback=%v large=%v image=%v action=%v cta=%v unknown=%d",
			tag(row.ThreadKey), tagOf(row.MessageId), row.AttachmentFbid != "", tagOf(row.AttachmentFbid), row.AttachmentIndex,
			row.PreviewUrl != "", row.PreviewUrlFallback != "", row.PreviewUrlLarge != "", row.ImageUrl != "",
			row.DefaultActionUrl != "", row.DefaultCtaId != 0 || row.AttachmentCta1Id != 0, len(row.Unrecognized))
		if row.MessageId == "" {
			continue
		}
		rows := rowsFor(row.ThreadKey, row.MessageId)
		logf("share text shape connection=lightspeed id=%s kind=item title=%v picture=%v playable=%v",
			tagOf(row.MessageId), strings.TrimSpace(row.TitleText) != "",
			firstOf(row.PreviewUrl, row.PreviewUrlFallback, row.PreviewUrlLarge, row.ImageUrl) != "", row.PlayableUrl != "")
		key := shareRowKey{row.AttachmentFbid, row.AttachmentIndex}
		merged := *row
		if previous := rows.items[key]; previous != nil {
			// A link/title-only row cannot erase the picture that already arrived. When any new picture field is
			// supplied, use that new group as a whole instead of preferring an older large/primary URL over it.
			if firstOf(row.PreviewUrl, row.PreviewUrlFallback, row.PreviewUrlLarge, row.ImageUrl) == "" {
				merged.PreviewUrl, merged.PreviewUrlFallback = previous.PreviewUrl, previous.PreviewUrlFallback
				merged.PreviewUrlLarge, merged.ImageUrl = previous.PreviewUrlLarge, previous.ImageUrl
				merged.PreviewUrlMimeType = previous.PreviewUrlMimeType
				merged.PreviewWidth, merged.PreviewHeight = previous.PreviewWidth, previous.PreviewHeight
			}
			merged.TitleText, merged.SubtitleText = firstOf(row.TitleText, previous.TitleText), firstOf(row.SubtitleText, previous.SubtitleText)
			if row.DefaultActionUrl == "" && row.DefaultCtaId == 0 && row.AttachmentCta1Id == 0 && row.AttachmentCta2Id == 0 && row.AttachmentCta3Id == 0 {
				merged.DefaultActionUrl, merged.DefaultCtaId = previous.DefaultActionUrl, previous.DefaultCtaId
				merged.DefaultCtaTitle, merged.Cta1Title = previous.DefaultCtaTitle, previous.Cta1Title
				merged.AttachmentCta1Id, merged.AttachmentCta2Id, merged.AttachmentCta3Id = previous.AttachmentCta1Id, previous.AttachmentCta2Id, previous.AttachmentCta3Id
			}
		}
		rows.items[key] = &merged
	}
	for _, row := range tbl.LSInsertAttachmentCta {
		logf("share cta chat=%s message=%s fbid=%v attachment=%s index=%d id=%v action=%v type=%s titled=%v form=%s unknown=%d",
			tag(row.ThreadKey), tagOf(row.MessageId), row.AttachmentFbid != "", tagOf(row.AttachmentFbid), row.AttachmentIndex,
			row.CtaId != 0, row.ActionUrl != "", ctaTypeWord(row.Type_), strings.TrimSpace(row.Title) != "", linkForm(row.ActionUrl), len(row.Unrecognized))
		if row.MessageId == "" {
			continue
		}
		rowsFor(row.ThreadKey, row.MessageId).ctas[shareCTAKey{shareRowKey{row.AttachmentFbid, row.AttachmentIndex}, row.CtaId}] = row
	}
	for key, rows := range dirty {
		current := s.messages[key.thread][key.message]
		if current != nil && current.sender == metaAIMessengerID && current.sender != s.self &&
			!current.encrypted && !current.unsent && !s.revoked[key.message] {
			text := rows.textOnlyTitles()
			if current.cardText != text {
				current.cardText = text
				note(key.thread, key.message)
			}
		}
		if current != nil && !current.encrypted {
			if receipt := rows.marketplaceReceipt(); current.receipt != receipt {
				current.receipt = receipt
				note(key.thread, key.message)
			}
		}
		template, templated := rows.template()
		if templated {
			template.logShape(key.message)
		}
		// A laid-out card's words are its message's when it has no picture (the question); with one, they are the
		// picture card's title and lines (the listing). Its choices are the message's either way.
		if templated && current != nil && !current.encrypted && current.sender != metaAIMessengerID && current.sender != s.self {
			// template() keeps only the lines of cards without a picture; a pictured card's lines are its own title.
			text := strings.Join(template.lines, "\n")
			current.carded = true
			if current.cardText != text || !slices.Equal(current.choices, template.choices) {
				current.cardText, current.choices = text, template.choices
				note(key.thread, key.message)
			}
			// Changed or not: after a restart the words come back from the kept store, while the server may still hold the
			// message as it was before they were read (main.go's login sends these).
			card(key.thread, key.message)
		}
		drawn := map[string]bool{}
		// Not for a laid-out card, whose words are the message's (above), Meta AI's, whose words are its reply, or
		// Marketplace's receipt, which Messenger's phone app does not draw.
		words := !templated && current != nil && current.sender != metaAIMessengerID && !rows.marketplaceReceipt()
		for _, candidate := range rows.thumbnails(key, words) {
			worded := pictureless(candidate.id, candidate.link, candidate.mime)
			if !worded && (candidate.source == "" || !strings.HasPrefix(candidate.mime, "image/")) {
				continue
			}
			// Identical visuals from a container/item are one card. Older builds stored a sole item under its FBID;
			// reuse that cached ID only when its actual picture agrees, never merely because two FBIDs match.
			for _, old := range s.attached[key.message] {
				if worded {
					break
				}
				if old.id == candidate.id {
					break
				}
				if old.source == candidate.source && !old.video && !old.animated &&
					(sameLink(old.link, candidate.link) || (old.id == candidate.legacyID && old.link == "")) {
					candidate.id = old.id
					break
				}
			}
			// A repeated refresh must not duplicate cards; late CTA rows must update even an already pictured card.
			if old := s.media[candidate.id]; old == nil || *old != *candidate.attachment {
				s.attach(key.message, candidate.attachment)
				note(key.thread, key.message)
			}
			drawn[candidate.id] = candidate.link != ""
		}
		links := 0
		for _, linked := range drawn {
			if linked {
				links++
			}
		}
		logf("share assembled chat=%s message=%s containers=%d items=%d ctas=%d thumbnails=%d linked=%d",
			tag(key.thread), tagOf(key.message), len(rows.containers), len(rows.items), len(rows.ctas), len(drawn), links)
	}
}

// The pinned upstream xmaAttachmentToMatrix renders TitleText when no media URL exists.
// Keep only explicit title fields; do not decode metadata or infer joins between differing cards.
// Marketplace's receipt under a buyer's first message ("Message sent", 2026-11-12): a card with no picture whose every
// button is Marketplace's own call-function, which only Facebook's apps can run. Messenger on the web draws it as a
// bubble; the Messenger phone app draws nothing. Any other card, or one with a picture, is not this.
func (rows *shareRows) marketplaceReceipt() bool {
	if len(rows.ctas) == 0 {
		return false
	}
	for _, cta := range rows.ctas {
		if cta.Type_ != "marketplace_xma_call_function" {
			return false
		}
	}
	for _, row := range rows.items {
		if firstOf(row.PreviewUrlLarge, row.PreviewUrl, row.PreviewUrlFallback, row.ImageUrl, row.PlayableUrl, row.PlayableUrlFallback) != "" {
			return false
		}
	}
	for _, row := range rows.containers {
		if firstOf(row.PreviewUrlLarge, row.PreviewUrl, row.PreviewUrlFallback, row.ImageUrl, row.ImageUrlFallback, row.PlayableUrl, row.PlayableUrlFallback) != "" {
			return false
		}
	}
	return true
}

func (rows *shareRows) textOnlyTitles() string {
	var titles []string
	seen := map[string]bool{}
	add := func(title string) {
		if strings.TrimSpace(title) != "" && !seen[title] {
			seen[title] = true
			titles = append(titles, title)
		}
	}
	for _, key := range orderedShareKeys(rows.items) {
		row := rows.items[key]
		if firstOf(row.PreviewUrlLarge, row.PreviewUrl, row.PreviewUrlFallback, row.ImageUrl, row.PlayableUrl, row.PlayableUrlFallback) == "" {
			add(row.TitleText)
		}
	}
	for _, key := range orderedShareKeys(rows.containers) {
		row := rows.containers[key]
		if firstOf(row.PreviewUrlLarge, row.PreviewUrl, row.PreviewUrlFallback, row.ImageUrl, row.ImageUrlFallback, row.PlayableUrl, row.PlayableUrlFallback) == "" {
			add(row.TitleText)
		}
	}
	return strings.Join(titles, "\n\n")
}

func orderedShareKeys[T any](rows map[shareRowKey]T) []shareRowKey {
	keys := make([]shareRowKey, 0, len(rows))
	for key := range rows {
		keys = append(keys, key)
	}
	sort.Slice(keys, func(i, j int) bool {
		if keys[i].index != keys[j].index {
			return keys[i].index < keys[j].index
		}
		return keys[i].fbid < keys[j].fbid
	})
	return keys
}

const itemCardMark = ":xma-item:"

// The attachment id an item's card was made for (thumbnails names it), or "" for any other card. An item and a container
// under one attachment id are two rows of one share: every pasted link whose card came twice had both, the item with
// the larger picture, the two pictures at different addresses (2026-12-01, nine messages). The item's card is the
// share's, and the container's, kept under the bare attachment id, gives way to it (store.attach).
func itemCardShare(id string) string {
	_, rest, ok := strings.Cut(id, itemCardMark)
	if at := strings.LastIndexByte(rest, ':'); ok && at > 0 {
		return rest[:at]
	}
	return ""
}

// The cards of a message's share, and with words set, the card of words Messenger draws for one that came with no picture.
func (rows *shareRows) thumbnails(message shareMessageKey, words bool) []shareThumbnail {
	result := rows.pictured(message)
	if len(result) == 0 && words {
		if card := rows.wordsCard(message); card != nil {
			result = append(result, shareThumbnail{attachment: card})
		}
	}
	return result
}

// A page shared from another app's share button comes as a message with no words of its own and Facebook's card for it,
// sometimes with no picture: a title, a line under it, and a button to the page. Left out, the message had nothing to
// draw and was missing from its conversation in the window and on the phone (2026-12-01). Messenger draws the card from
// its words; so does this, with no mime (pictureless). One id a message: Facebook makes one card a message, and its card
// with a picture, if one comes later, takes this one's place (store.attach).
func (rows *shareRows) wordsCard(message shareMessageKey) *attachment {
	worded := func(title, subtitle, link, action string) *attachment {
		title, subtitle = strings.TrimSpace(title), strings.TrimSpace(subtitle)
		if title == "" || shareWebLink(link) == "" {
			return nil
		}
		if subtitle == title {
			subtitle = ""
		}
		return &attachment{id: strconv.FormatInt(message.thread, 10) + ":" + message.message + ":xma-words",
			name: title, description: subtitle, link: link, actionTitle: action}
	}
	for _, key := range orderedShareKeys(rows.items) {
		row := rows.items[key]
		link, action := rows.cardAction(key, row.DefaultActionUrl, firstOf(row.Cta1Title, row.DefaultCtaTitle),
			row.DefaultCtaId, row.AttachmentCta1Id, row.AttachmentCta2Id, row.AttachmentCta3Id)
		if card := worded(row.TitleText, row.SubtitleText, link, action); card != nil {
			return card
		}
	}
	for _, key := range orderedShareKeys(rows.containers) {
		row := rows.containers[key]
		link, action := rows.cardAction(key, row.ActionUrl, firstOf(row.Cta1Title, row.DefaultCtaTitle),
			row.DefaultCtaId, row.AttachmentCta1Id, row.AttachmentCta2Id, row.AttachmentCta3Id)
		if card := worded(row.TitleText, row.SubtitleText, link, action); card != nil {
			return card
		}
	}
	return nil
}

func (rows *shareRows) pictured(message shareMessageKey) []shareThumbnail {
	var result []shareThumbnail
	pictured := map[string]bool{}
	for _, key := range orderedShareKeys(rows.items) {
		row := rows.items[key]
		// These fields explicitly describe pictures. PlayableUrl may be an MP4 and is never a JPEG fallback.
		source := firstOf(row.PreviewUrlLarge, row.PreviewUrl, row.PreviewUrlFallback, row.ImageUrl)
		if source == "" {
			continue
		}
		pictured[key.fbid] = key.fbid != ""
		link, action := rows.cardAction(key, row.DefaultActionUrl, firstOf(row.Cta1Title, row.DefaultCtaTitle),
			row.DefaultCtaId, row.AttachmentCta1Id, row.AttachmentCta2Id, row.AttachmentCta3Id)
		result = append(result, shareThumbnail{attachment: &attachment{
			id:   strconv.FormatInt(message.thread, 10) + ":" + message.message + itemCardMark + key.fbid + ":" + strconv.FormatInt(key.index, 10),
			name: firstOf(row.TitleText, row.SubtitleText, "Shared link"), mime: previewType(row.PreviewUrlMimeType), source: source,
			width: row.PreviewWidth, height: row.PreviewHeight, link: link, actionTitle: action,
			// A share with something to play behind it is a reel or a video; the picture gets a play badge for it.
			play: row.PlayableUrl != "" || playableLink(linkDestination(row.DefaultActionUrl)),
		}, legacyID: row.AttachmentFbid})
	}
	for _, key := range orderedShareKeys(rows.containers) {
		row := rows.containers[key]
		if pictured[row.AttachmentFbid] {
			continue
		}
		source := firstOf(row.PreviewUrlLarge, row.PreviewUrl, row.PreviewUrlFallback, row.ImageUrl, row.ImageUrlFallback)
		if source == "" && row.XmaDataclass != "" {
			// This container's own layout, never another card's on the same message.
			if own, ok := parseCardTemplate(row.XmaDataclass); ok && own.picture != "" {
				id := firstOf(row.AttachmentFbid, row.MessageId+":xma:"+strconv.FormatInt(row.AttachmentIndex, 10))
				title, lines := "Shared link", []string(nil)
				if len(own.lines) > 0 {
					title, lines = own.lines[0], own.lines[1:]
				}
				result = append(result, shareThumbnail{attachment: &attachment{
					id: id, name: title, description: strings.Join(lines, "\n"), mime: "image/jpeg", source: own.picture,
					link: own.link,
				}, legacyID: id})
			}
			continue
		}
		if source == "" {
			continue
		}
		id := row.AttachmentFbid
		if id == "" {
			id = row.MessageId + ":xma:" + strconv.FormatInt(row.AttachmentIndex, 10)
		}
		link, action := rows.cardAction(key, row.ActionUrl, firstOf(row.Cta1Title, row.DefaultCtaTitle),
			row.DefaultCtaId, row.AttachmentCta1Id, row.AttachmentCta2Id, row.AttachmentCta3Id)
		result = append(result, shareThumbnail{attachment: &attachment{
			id: id, name: firstOf(row.TitleText, row.SubtitleText, shareName(row, nil)),
			mime: previewType(row.PreviewUrlMimeType), source: source, width: row.PreviewWidth, height: row.PreviewHeight,
			link: link, actionTitle: action,
			play: row.PlayableUrl != "" || playableLink(linkDestination(row.ActionUrl)),
		}, legacyID: id})
	}
	return result
}

// Where a card leads and what its button says. The button's words go with the action they name: a card's own address
// beats its CTA's, and takes the CTA's words only when both lead to one place.
func (rows *shareRows) cardAction(attachment shareRowKey, direct, rowTitle string, ids ...int64) (link, title string) {
	action := rows.cta(attachment, ids...)
	switch {
	case direct == "" && action != nil:
		link, title = action.ActionUrl, action.Title
	case direct != "" && action != nil && sameLink(direct, action.ActionUrl):
		link, title = direct, action.Title
	default:
		link = direct
	}
	if link == "" {
		return "", ""
	}
	return linkDestination(link), strings.TrimSpace(firstOf(strings.TrimSpace(title), rowTitle))
}

// Explicit CTA IDs select the intended action when several buttons exist. The upstream WrapMessages fallback joins
// CTA to XMA by AttachmentFbid; scope that lookup to the same message and never match empty FBIDs or invented IDs.
func (rows *shareRows) cta(attachment shareRowKey, ids ...int64) *table.LSInsertAttachmentCta {
	for _, id := range ids {
		if id == 0 {
			continue
		}
		var found *table.LSInsertAttachmentCta
		for key, row := range rows.ctas {
			if key.id != id || row.ActionUrl == "" {
				continue
			}
			if found != nil && found.ActionUrl != row.ActionUrl {
				return nil
			}
			if found == nil || betterCTA(row, found) {
				found = row
			}
		}
		if found != nil {
			return found
		}
	}
	if attachment.fbid == "" {
		return nil
	}
	// A Marketplace listing names no CTA and carries two different actions (2026-10-31), and declining to choose drew
	// it as a bare photo. All of them belong to this card, so take the one most like the button Messenger draws; the
	// encrypted connection's cards already take their first web link.
	var chosen *table.LSInsertAttachmentCta
	actions := 0
	for key, row := range rows.ctas {
		if key.fbid != attachment.fbid || row.ActionUrl == "" {
			continue
		}
		actions++
		if chosen == nil || betterCTA(row, chosen) {
			chosen = row
		}
	}
	if chosen != nil && actions > 1 {
		logf("share cta chosen attachment=%s actions=%d id=%s type=%s titled=%v form=%s", tagOf(attachment.fbid), actions,
			tag(chosen.CtaId), ctaTypeWord(chosen.Type_), strings.TrimSpace(chosen.Title) != "", linkForm(chosen.ActionUrl))
	}
	return chosen
}

func ctaRank(row *table.LSInsertAttachmentCta) int {
	// The label outranks the type: Marketplace's "View listing" is an xma_open_native with a web address (2026-11-01).
	rank := 0
	if shareWebLink(row.ActionUrl) != "" {
		rank += 4
	}
	if strings.TrimSpace(row.Title) != "" {
		rank += 2
	}
	if row.Type_ == "xma_web_url" {
		rank++
	}
	return rank
}

// The rows live in a map, so ties break on the rows themselves: a card must not change destination between assemblies.
func betterCTA(row, than *table.LSInsertAttachmentCta) bool {
	if a, b := ctaRank(row), ctaRank(than); a != b {
		return a > b
	}
	if row.CtaId != than.CtaId {
		return row.CtaId < than.CtaId
	}
	return row.ActionUrl < than.ActionUrl
}

// Facebook's own word for a CTA, for the log. Anything but such a word is not repeated.
func ctaTypeWord(value string) string {
	if value == "" {
		return "none"
	}
	if len(value) > 40 || strings.Trim(value, "abcdefghijklmnopqrstuvwxyz0123456789_") != "" {
		return "other"
	}
	return value
}

// Which columns a row carried that the pinned table does not name, by position only ("none" when there are none).
func columnPositions(columns map[int]any) string {
	if len(columns) == 0 {
		return "none"
	}
	positions := make([]int, 0, len(columns))
	for position := range columns {
		positions = append(positions, position)
	}
	sort.Ints(positions)
	words := make([]string, len(positions))
	for index, position := range positions {
		words[index] = strconv.Itoa(position)
	}
	return strings.Join(words, ",")
}

// What kind of place an address is, for the log, which never holds the address.
func linkForm(link string) string {
	target := linkDestination(link)
	if shareWebLink(target) == "" {
		return "native"
	}
	lowered := strings.ToLower(target)
	switch {
	case strings.Contains(lowered, "facebook.com/marketplace/"):
		return "marketplace"
	case strings.Contains(lowered, "facebook.com/"):
		return "facebook"
	case strings.Contains(lowered, "messenger.com/"):
		return "messenger"
	}
	return "other"
}

// Whether an address is somewhere that plays. Facebook marks this outright on the encrypted connection, and not at
// all on the ordinary one: a shared reel arrives with a picture, a title and an address, and nothing that says the
// address is a video. The address itself is the only thing left to go on, so these are the forms Facebook and the
// sites people share from use for a video, and nothing is inferred beyond them.
func playableLink(link string) bool {
	lowered := strings.ToLower(link)
	for _, mark := range []string{
		"facebook.com/share/v/", "facebook.com/reel/", "facebook.com/watch", "fb.watch/",
		"instagram.com/reel", "youtube.com/watch", "youtu.be/", "tiktok.com/",
	} {
		if strings.Contains(lowered, mark) {
			return true
		}
	}
	return false
}

// What a message's cards that Facebook lays out itself (template.go) give the message: the lines of those without a
// picture (a pictured one is its own card, thumbnails), every card's choices and how each press reads. Each card is
// read on its own, so two never share one's picture or words (code review, 2026-11-14).
func (rows *shareRows) template() (cardTemplate, bool) {
	var merged cardTemplate
	found := false
	for _, key := range orderedShareKeys(rows.containers) {
		dataclass := rows.containers[key].XmaDataclass
		if dataclass == "" {
			continue
		}
		card, ok := parseCardTemplate(dataclass)
		if !ok {
			continue
		}
		found = true
		if card.picture == "" {
			merged.lines = append(merged.lines, card.lines...)
		} else {
			merged.picture, merged.link = firstOf(merged.picture, card.picture), firstOf(merged.link, card.link)
		}
		merged.choices = append(merged.choices, card.choices...)
		merged.parts = strings.TrimSpace(merged.parts + " " + card.parts)
	}
	return merged, found
}
