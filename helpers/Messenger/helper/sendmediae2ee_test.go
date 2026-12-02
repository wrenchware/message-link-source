package main

import (
	"bytes"
	"encoding/binary"
	"hash/crc32"
	"image"
	"image/color"
	"image/jpeg"
	"image/png"
	"testing"

	"go.mau.fi/whatsmeow"
	"go.mau.fi/whatsmeow/proto/waConsumerApplication"
)

func TestShapeOfPicksMessengerMessageKind(t *testing.T) {
	for _, want := range []struct {
		mime   string
		shape  string
		upload whatsmeow.MediaType
		gif    bool
	}{
		{"image/jpeg", "image", whatsmeow.MediaImage, false},
		{"IMAGE/PNG", "image", whatsmeow.MediaImage, false},
		// A gif goes as a video that plays by itself, which is what Messenger's own clients expect.
		{"image/gif", "video", whatsmeow.MediaVideo, true},
		{"video/mp4", "video", whatsmeow.MediaVideo, false},
		{"audio/mpeg", "audio", whatsmeow.MediaAudio, false},
		{"application/pdf", "document", whatsmeow.MediaDocument, false},
		{"", "document", whatsmeow.MediaDocument, false},
	} {
		got := shapeOf(want.mime)
		if got.shape != want.shape || got.upload != want.upload || got.gif != want.gif {
			t.Fatalf("%q became %+v, wanted %s/%v/%v", want.mime, got, want.shape, want.upload, want.gif)
		}
	}
}

func TestClampToCoverNeverDescribesNothing(t *testing.T) {
	if w, h := clampToCover(1200, 600); w != 400 || h != 200 {
		t.Fatalf("1200x600 clamped to %dx%d", w, h)
	}
	if w, h := clampToCover(600, 1200); w != 200 || h != 400 {
		t.Fatalf("600x1200 clamped to %dx%d", w, h)
	}
	if w, h := clampToCover(320, 240); w != 320 || h != 240 {
		t.Fatalf("a small picture was resized to %dx%d", w, h)
	}
	// An unreadable file still has to be described as something: iOS draws nothing for an empty thumbnail size.
	if w, h := clampToCover(0, 0); w != 400 || h != 400 {
		t.Fatalf("unknown size became %dx%d", w, h)
	}
}

func TestPreparePictureReadsSizeAndFixesRefusedPNG(t *testing.T) {
	// A paletted PNG is one of the colour models Messenger will not draw.
	paletted := image.NewPaletted(image.Rect(0, 0, 7, 3), color.Palette{color.Black, color.White})
	var encoded bytes.Buffer
	if png.Encode(&encoded, paletted) != nil {
		t.Fatal("could not build the test picture")
	}
	data, width, height, ok := preparePicture(encoded.Bytes(), "image/png")
	if !ok || width != 7 || height != 3 {
		t.Fatalf("size read as %dx%d", width, height)
	}
	config, err := png.DecodeConfig(bytes.NewReader(data))
	if err != nil {
		t.Fatalf("the re-encoded picture is not a png: %v", err)
	}
	if _, ok := config.ColorModel.(color.Palette); ok {
		t.Fatal("the refused colour model survived")
	}
	// Anything that is not a picture is handed on untouched and unmeasured.
	same, w, h, ok := preparePicture([]byte("not a picture"), "application/pdf")
	if !ok || string(same) != "not a picture" || w != 0 || h != 0 {
		t.Fatalf("a document was altered: %q %dx%d", same, w, h)
	}
}

// A phone's camera stores a photo held upright as sideways pixels and an EXIF orientation that turns it. Messenger lays
// out the box from the size sent and draws the turned photo inside it, so a size read from the stored pixels crops a
// portrait photo to a landscape strip.
func TestPreparePictureDescribesAPhotoAsItIsShown(t *testing.T) {
	var encoded bytes.Buffer
	if jpeg.Encode(&encoded, image.NewGray(image.Rect(0, 0, 8, 4)), nil) != nil {
		t.Fatal("could not build the test picture")
	}
	stored := encoded.Bytes()
	for _, want := range []struct {
		name          string
		data          []byte
		width, height int
	}{
		{"no EXIF", stored, 8, 4},
		{"turned a quarter, little-endian", withOrientation(stored, 6, false), 4, 8},
		{"turned three quarters, big-endian", withOrientation(stored, 8, true), 4, 8},
		{"mirrored and turned", withOrientation(stored, 5, true), 4, 8},
		{"upside down", withOrientation(stored, 3, false), 8, 4},
		{"upright", withOrientation(stored, 1, true), 8, 4},
		{"orientation out of range", withOrientation(stored, 9, false), 8, 4},
		{"EXIF cut short", afterStart(stored, []byte("\xFF\xE1\x00\x0CExif\x00\x00MM\x00*")), 8, 4},
		// Only a single SHORT is an orientation; readers ignore any other shape.
		{"orientation with two values", afterStart(stored, exifSegment(6, 2, false)), 8, 4},
		// A restart marker stands alone, and a stray byte before a marker is passed over, as decoders do.
		{"restart marker before EXIF", afterStart(stored, []byte{0xFF, 0xD0}, exifSegment(6, 1, false)), 4, 8},
		{"stray byte before EXIF", afterStart(stored, []byte{0x00}, exifSegment(6, 1, true)), 4, 8},
		// An empty EXIF block is passed over for the real one, as Chromium does; an XMP block first changes nothing.
		{"empty EXIF block first", afterStart(stored, []byte("\xFF\xE1\x00\x08Exif\x00\x00"), exifSegment(6, 1, false)), 4, 8},
		{"XMP block first", afterStart(stored, []byte("\xFF\xE1\x00\x0Chttp://ns\x00"), exifSegment(8, 1, true)), 4, 8},
	} {
		data, width, height, ok := preparePicture(want.data, "image/jpeg")
		if !ok || width != want.width || height != want.height {
			t.Errorf("%s: described as %dx%d, wanted %dx%d", want.name, width, height, want.width, want.height)
		}
		if !bytes.Equal(data, want.data) {
			t.Errorf("%s: the photo's bytes were changed", want.name)
		}
	}
}

// The JPEG with an EXIF block holding only an orientation, put right after its start marker as cameras write it.
func withOrientation(stored []byte, orientation uint16, bigEndian bool) []byte {
	return afterStart(stored, exifSegment(orientation, 1, bigEndian))
}

// The JPEG with segments put right after its start marker.
func afterStart(stored []byte, segments ...[]byte) []byte {
	out := []byte{0xFF, 0xD8}
	for _, segment := range segments {
		out = append(out, segment...)
	}
	return append(out, stored[2:]...)
}

// An APP1 EXIF segment whose IFD0 holds only an orientation tag of [count] SHORTs, the first being [orientation].
func exifSegment(orientation uint16, count uint32, bigEndian bool) []byte {
	body := append([]byte("Exif\x00\x00"), exifTIFF(orientation, count, bigEndian)...)
	segment := binary.BigEndian.AppendUint16([]byte{0xFF, 0xE1}, uint16(len(body)+2))
	return append(segment, body...)
}

// A PNG stores its orientation in an eXIf chunk, which some renderers apply and others ignore. A turned PNG is sent with
// the turn already in its pixels, so every client draws it the same way and its size is the drawn one. The re-encode a
// color model Messenger refuses needs must not drop the chunk without applying it.
func TestPreparePictureSendsATurnedPNGAsItIsShown(t *testing.T) {
	// Two marks fix where the picture went: red at the stored top-left, green at the stored top-right.
	stored := image.NewNRGBA(image.Rect(0, 0, 3, 2))
	for i := range stored.Pix {
		stored.Pix[i] = 0xFF
	}
	red, green := color.NRGBA{0xFF, 0, 0, 0xFF}, color.NRGBA{0, 0xFF, 0, 0xFF}
	stored.SetNRGBA(0, 0, red)
	stored.SetNRGBA(2, 0, green)
	// One translucent pixel keeps the picture NRGBA, a model Messenger draws, so only the turn can change it.
	stored.SetNRGBA(1, 1, color.NRGBA{0xFF, 0xFF, 0xFF, 0x80})
	var plain bytes.Buffer
	if png.Encode(&plain, stored) != nil {
		t.Fatal("could not build the test picture")
	}
	type point struct{ x, y int }
	for _, want := range []struct {
		orientation   uint16
		width, height int
		red, green    point
	}{
		{1, 3, 2, point{0, 0}, point{2, 0}},
		{2, 3, 2, point{2, 0}, point{0, 0}},
		{3, 3, 2, point{2, 1}, point{0, 1}},
		{4, 3, 2, point{0, 1}, point{2, 1}},
		{5, 2, 3, point{0, 0}, point{0, 2}},
		{6, 2, 3, point{1, 0}, point{1, 2}},
		{7, 2, 3, point{1, 2}, point{1, 0}},
		{8, 2, 3, point{0, 2}, point{0, 0}},
	} {
		data, width, height, ok := preparePicture(pngWithExif(plain.Bytes(), want.orientation, false), "image/png")
		if !ok || width != want.width || height != want.height {
			t.Errorf("orientation %d: described as %dx%d, wanted %dx%d", want.orientation, width, height, want.width, want.height)
			continue
		}
		drawn, err := png.Decode(bytes.NewReader(data))
		if err != nil {
			t.Fatalf("orientation %d: what is sent is not a png: %v", want.orientation, err)
		}
		if drawn.Bounds().Dx() != want.width || drawn.Bounds().Dy() != want.height {
			t.Errorf("orientation %d: sent %v, described as %dx%d", want.orientation, drawn.Bounds(), width, height)
		}
		if color.NRGBAModel.Convert(drawn.At(want.red.x, want.red.y)) != red || color.NRGBAModel.Convert(drawn.At(want.green.x, want.green.y)) != green {
			t.Errorf("orientation %d: the picture was not turned as it is shown", want.orientation)
		}
		if want.orientation > 1 && pngOrientation(data) != 0 {
			t.Errorf("orientation %d: the turn was applied and still sent, so a renderer that reads it turns it twice", want.orientation)
		}
	}
	// The colour model Messenger refuses is re-encoded with the turn applied, not dropped.
	paletted := image.NewPaletted(image.Rect(0, 0, 7, 3), color.Palette{color.Black, color.White})
	var encoded bytes.Buffer
	if png.Encode(&encoded, paletted) != nil {
		t.Fatal("could not build the test picture")
	}
	if data, width, height, ok := preparePicture(pngWithExif(encoded.Bytes(), 6, true), "image/png"); !ok || width != 3 || height != 7 {
		t.Errorf("a turned paletted png was described as %dx%d", width, height)
	} else if config, err := png.DecodeConfig(bytes.NewReader(data)); err != nil || config.Width != 3 || config.Height != 7 {
		t.Errorf("a turned paletted png was sent as %dx%d (%v)", config.Width, config.Height, err)
	}
	// An upright PNG, and one whose eXIf comes after its pixels where readers ignore it, go as they were.
	for name, data := range map[string][]byte{
		"upright":    pngWithExif(plain.Bytes(), 1, false),
		"after IDAT": pngWithExifBefore(plain.Bytes(), 6, "IEND"),
		"no eXIf":    plain.Bytes(),
		"cut short":  plain.Bytes()[:40],
	} {
		sent, _, _, ok := preparePicture(data, "image/png")
		if !ok || !bytes.Equal(sent, data) {
			t.Errorf("%s: the picture's bytes were changed", name)
		}
	}
}

// The PNG with an eXIf chunk right after its header, where the PNG specification puts it.
func pngWithExif(stored []byte, orientation uint16, bigEndian bool) []byte {
	return pngInsert(stored, 33, pngChunk("eXIf", exifTIFF(orientation, 1, bigEndian)))
}

// The PNG with an eXIf chunk just before its first chunk of the given kind.
func pngWithExifBefore(stored []byte, orientation uint16, kind string) []byte {
	return pngInsert(stored, bytes.Index(stored, []byte(kind))-4, pngChunk("eXIf", exifTIFF(orientation, 1, false)))
}

func pngInsert(stored []byte, at int, chunk []byte) []byte {
	out := append([]byte{}, stored[:at]...)
	out = append(out, chunk...)
	return append(out, stored[at:]...)
}

func pngChunk(kind string, body []byte) []byte {
	chunk := binary.BigEndian.AppendUint32(nil, uint32(len(body)))
	chunk = append(chunk, kind...)
	chunk = append(chunk, body...)
	return binary.BigEndian.AppendUint32(chunk, crc32.ChecksumIEEE(chunk[4:]))
}

// Go reads no HEIF picture (HEIC, AVIF), which left a phone's HEIC described by the unknown size. Its size is in the
// container: the primary item's ispe, turned by its irot, which every HEIF reader applies.
func TestPreparePictureReadsAHEIFSizeFromItsContainer(t *testing.T) {
	for _, want := range []struct {
		name          string
		data          []byte
		width, height int
	}{
		{"upright", heif("heic", 1, 0), 4032, 3024},
		{"turned a quarter", heif("heic", 1, 1), 3024, 4032},
		{"turned half", heif("mif1", 1, 2), 4032, 3024},
		{"turned three quarters", heif("avif", 1, 3), 3024, 4032},
		// The thumbnail item comes first among the properties, but the primary item's size is the picture's.
		{"thumbnail first", heif("heic", 2, 1), 240, 320},
		// A crop (clap) changes the shape before the turn does.
		{"cropped then turned", heifFile(heifFixture{brand: "heic", primary: 1, quarters: 1, crop: true}), 2000, 3000},
		// An item may be associated in a second ipma, of another version; the primary may have a 32-bit id.
		{"second ipma", heifFile(heifFixture{brand: "heic", primary: 1, quarters: 3, wideIDs: true}), 3024, 4032},
		{"not HEIF", []byte("\x00\x00\x00\x10ftypqt  \x00\x00\x00\x00"), 0, 0},
		{"cut short", heif("heic", 1, 1)[:60], 0, 0},
	} {
		data, width, height, ok := preparePicture(want.data, "image/heic")
		if !ok || width != want.width || height != want.height {
			t.Errorf("%s: described as %dx%d, wanted %dx%d", want.name, width, height, want.width, want.height)
		}
		if !bytes.Equal(data, want.data) {
			t.Errorf("%s: the picture's bytes were changed", want.name)
		}
	}
}

// A HEIF file of two items: item 1 the picture (4032x3024, turned [quarters] counter-clockwise), item 2 a 320x240
// thumbnail, whose size is listed first; [primary] names which is the picture shown.
func heif(brand string, primary uint32, quarters byte) []byte {
	return heifFile(heifFixture{brand: brand, primary: primary, quarters: quarters})
}

type heifFixture struct {
	brand    string
	primary  uint32
	quarters byte
	// Item 1 cropped to 3000x2000 (a clap of 6000/2 by 2000/1) before its turn.
	crop bool
	// Item 1's properties in a second ipma, of version 1 (32-bit item ids), and the primary named by a 32-bit pitm.
	wideIDs bool
}

func heifFile(f heifFixture) []byte {
	box := func(kind string, parts ...[]byte) []byte {
		body := bytes.Join(parts, nil)
		return append(append(binary.BigEndian.AppendUint32(nil, uint32(8+len(body))), kind...), body...)
	}
	u32 := func(values ...uint32) []byte {
		var out []byte
		for _, value := range values {
			out = binary.BigEndian.AppendUint32(out, value)
		}
		return out
	}
	full := []byte{0, 0, 0, 0}
	ispe := func(width, height uint32) []byte { return box("ispe", full, u32(width, height)) }
	// Properties: 1 the thumbnail's size, 2 the picture's, 3 its turn, 4 a crop.
	ipco := box("ipco", ispe(320, 240), ispe(4032, 3024), box("irot", []byte{f.quarters}), box("clap", u32(6000, 2, 2000, 1, 0, 1, 0, 1)))
	// Item 1 has properties 2, the crop if asked, and 3 (the turn marked essential); item 2 has property 1 and the same turn.
	picture := []byte{0x02}
	if f.crop {
		picture = append(picture, 0x84)
	}
	picture = append(picture, 0x83)
	thumbnail := []byte{0, 2, 2, 0x01, 0x83}
	ipma := box("ipma", full, u32(2), []byte{0, 1, byte(len(picture))}, picture, thumbnail)
	pitm := box("pitm", full, binary.BigEndian.AppendUint16(nil, uint16(f.primary)))
	if f.wideIDs {
		ipma = append(box("ipma", full, u32(1), thumbnail), box("ipma", []byte{1, 0, 0, 0}, u32(1, 1), []byte{byte(len(picture))}, picture)...)
		pitm = box("pitm", []byte{1, 0, 0, 0}, u32(f.primary))
	}
	meta := box("meta", full, box("hdlr", full, make([]byte, 4), []byte("pict"), make([]byte, 13)), pitm, box("iprp", ipco, ipma))
	ftyp := box("ftyp", []byte(f.brand), make([]byte, 4), []byte("mif1"))
	return append(append(ftyp, meta...), box("mdat", make([]byte, 16))...)
}

// A TIFF block whose IFD0 holds only an orientation tag of [count] SHORTs, the first being [orientation].
func exifTIFF(orientation uint16, count uint32, bigEndian bool) []byte {
	var order binary.AppendByteOrder = binary.LittleEndian
	tiff := []byte("II*\x00")
	if bigEndian {
		order, tiff = binary.BigEndian, []byte("MM\x00*")
	}
	tiff = order.AppendUint32(tiff, 8)           // IFD0 follows the header
	tiff = order.AppendUint16(tiff, 1)           // one entry
	tiff = order.AppendUint16(tiff, 0x0112)      // Orientation
	tiff = order.AppendUint16(tiff, 3)           // SHORT
	tiff = order.AppendUint32(tiff, count)       // how many values
	tiff = order.AppendUint16(tiff, orientation) // held in the first two bytes of the value field
	return append(tiff, 0, 0, 0, 0, 0, 0)        // the rest of the value field, then no next IFD
}

// A PNG that would have to be decoded to be re-encoded, but claims more pixels than are ever decoded, is refused.
func TestPreparePictureRefusesOversizedPNG(t *testing.T) {
	wide := image.NewPaletted(image.Rect(0, 0, pictureMaxSide+1, 1), color.Palette{color.Black, color.White})
	var encoded bytes.Buffer
	if png.Encode(&encoded, wide) != nil {
		t.Fatal("could not build the test picture")
	}
	if _, _, _, ok := preparePicture(encoded.Bytes(), "image/png"); ok {
		t.Fatal("an oversized picture was accepted")
	}
}

// What is sent has to be readable by the same decoder that reads what arrives, or a sent file draws as nothing.
func TestWrappedMediaReadsBackAsAnAttachment(t *testing.T) {
	uploaded := &whatsmeow.UploadResponse{
		DirectPath:    "/v/t62.000-24/test",
		ObjectID:      "1",
		MediaKey:      bytes.Repeat([]byte{1}, 32),
		FileEncSHA256: bytes.Repeat([]byte{2}, 32),
		FileSHA256:    bytes.Repeat([]byte{3}, 32),
	}
	for _, want := range []struct {
		mime     string
		name     string
		text     string
		item     string
		animated bool
		video    bool
	}{
		{mime: "image/jpeg", name: "photo.jpg", text: "with a caption", item: "Photo"},
		{mime: "video/mp4", name: "clip.mp4", item: "Video", video: true},
		{mime: "image/gif", name: "loop.gif", item: "GIF", animated: true},
		{mime: "audio/mpeg", name: "song.mp3", item: "Audio"},
		{mime: "application/pdf", name: "statement.pdf", item: "statement.pdf"},
	} {
		content, err := wrapEncryptedMedia(shapeOf(want.mime), uploaded, []byte("0123456789"), want.name, want.mime, want.text, 800, 600)
		if err != nil {
			t.Fatalf("%s could not be wrapped: %v", want.mime, err)
		}
		item, held, caption := encryptedMedia(content, "sent")
		if item == nil || held == nil {
			t.Fatalf("%s read back as nothing", want.mime)
		}
		if item.name != want.item {
			t.Fatalf("%s was named %q, wanted %q", want.mime, item.name, want.item)
		}
		if item.mime != want.mime || item.size != 10 {
			t.Fatalf("%s read back as %q at %d bytes", want.mime, item.mime, item.size)
		}
		if item.animated != want.animated || item.video != want.video {
			t.Fatalf("%s read back animated=%v video=%v", want.mime, item.animated, item.video)
		}
		if caption != want.text {
			t.Fatalf("%s caption read back as %q", want.mime, caption)
		}
		if held.kind == "" {
			t.Fatalf("%s carries no download directions", want.mime)
		}
	}
}

// The caption belongs on the kinds that show one, and an empty one must not become the word "".
func TestWrappedMediaOmitsAnEmptyCaption(t *testing.T) {
	uploaded := &whatsmeow.UploadResponse{DirectPath: "/v/t62.000-24/test", MediaKey: bytes.Repeat([]byte{1}, 32)}
	content, err := wrapEncryptedMedia(shapeOf("image/jpeg"), uploaded, []byte("x"), "p.jpg", "image/jpeg", "", 10, 10)
	if err != nil {
		t.Fatal(err)
	}
	image, ok := content.Content.(*waConsumerApplication.ConsumerApplication_Content_ImageMessage)
	if !ok {
		t.Fatal("a photo was not wrapped as an image message")
	}
	if image.ImageMessage.GetCaption().GetText() != "" {
		t.Fatalf("an empty caption became %q", image.ImageMessage.GetCaption().GetText())
	}
}

// A recording made in the composer reads back as a voice message; the same audio chosen as a file stays audio, and
// the voice mark never reaches anything that is not audio.
func TestRecordedAudioIsSentAsAVoiceMessage(t *testing.T) {
	uploaded := &whatsmeow.UploadResponse{DirectPath: "/v/t62.000-24/test", MediaKey: bytes.Repeat([]byte{1}, 32)}
	for _, want := range []struct {
		voice bool
		name  string
	}{{voice: true, name: "Voice message"}, {voice: false, name: "Audio"}} {
		kind := shapeOf("audio/mp4")
		kind.voice = want.voice
		content, err := wrapEncryptedMedia(kind, uploaded, []byte("0123"), "Voice message.m4a", "audio/mp4", "", 0, 0)
		if err != nil {
			t.Fatal(err)
		}
		audio, ok := content.Content.(*waConsumerApplication.ConsumerApplication_Content_AudioMessage)
		if !ok || audio.AudioMessage.GetPTT() != want.voice {
			t.Fatalf("voice=%v was wrapped with push-to-talk %v", want.voice, ok && audio.AudioMessage.GetPTT())
		}
		if item, _, _ := encryptedMedia(content, "sent"); item == nil || item.name != want.name {
			t.Fatalf("voice=%v read back as %+v", want.voice, item)
		}
	}
	for _, mime := range []string{"image/jpeg", "video/mp4", "application/pdf", ""} {
		if voiceClip(true, mime) {
			t.Errorf("%q was marked a voice clip", mime)
		}
	}
	if !voiceClip(true, "audio/mp4") || !voiceClip(true, "Audio/MP4") || voiceClip(false, "audio/mp4") {
		t.Error("only audio asked for as a voice message is a voice clip")
	}
}

// A recording's length goes with it, as upstream's bridge sends one, so the other end can draw it before it is played.
// An audio message whose length was not given carries none rather than a made-up zero.
func TestVoiceMessageCarriesItsLength(t *testing.T) {
	uploaded := &whatsmeow.UploadResponse{DirectPath: "/v/t62.000-24/test", MediaKey: bytes.Repeat([]byte{1}, 32)}
	for _, want := range []struct {
		given float64
		sent  uint32
	}{{given: 7.4, sent: 7}, {given: 7.6, sent: 8}, {given: 0, sent: 0}, {given: -3, sent: 0}, {given: 1e9, sent: 0}} {
		kind := shapeOf("audio/mp4")
		kind.voice = true
		kind.seconds = wholeSeconds(want.given)
		content, err := wrapEncryptedMedia(kind, uploaded, []byte("0123"), "Voice message.m4a", "audio/mp4", "", 0, 0)
		if err != nil {
			t.Fatal(err)
		}
		audio, ok := content.Content.(*waConsumerApplication.ConsumerApplication_Content_AudioMessage)
		if !ok {
			t.Fatal("a recording was not wrapped as an audio message")
		}
		transport, err := audio.AudioMessage.Decode()
		if err != nil {
			t.Fatal(err)
		}
		ancillary := transport.GetAncillary()
		if ancillary.GetSeconds() != want.sent || (want.sent == 0) != (ancillary.GetSeconds() == 0 && ancillary.Seconds == nil) {
			t.Fatalf("a recording of %v seconds carried %v (set=%v)", want.given, ancillary.GetSeconds(), ancillary.Seconds != nil)
		}
	}
}
