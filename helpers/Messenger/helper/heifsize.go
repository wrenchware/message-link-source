package main

import "encoding/binary"

// The drawn size of a HEIF picture (HEIC, AVIF), which Go cannot decode: its primary item's ispe, cropped by its clap
// and turned by its irot. HEIF makes both transformations every reader applies, unlike EXIF's orientation, which it
// leaves as information. ok is false for anything that is not HEIF or names no size for its primary item. The boxes are
// walked in place, never listed: the file is the sender's, and a block of tiny boxes must not cost a descriptor each.
func heifSize(data []byte) (width, height int, ok bool) {
	ftyp, found := isoFirst(data)
	if !found || ftyp.kind != "ftyp" || !heifBrand(ftyp.body) {
		return 0, 0, false
	}
	meta := isoChild(data, "meta")
	if len(meta) < 4 {
		return 0, 0, false
	}
	meta = meta[4:]
	pitm := isoChild(meta, "pitm")
	if len(pitm) < 6 {
		return 0, 0, false
	}
	primary := uint32(binary.BigEndian.Uint16(pitm[4:]))
	if pitm[0] != 0 {
		if len(pitm) < 8 {
			return 0, 0, false
		}
		primary = binary.BigEndian.Uint32(pitm[4:])
	}
	iprp := isoChild(meta, "iprp")
	properties := isoChild(iprp, "ipco")
	// Each version and flags pair has its own ipma, so an item's associations may be in any of them.
	var indexes []int
	isoEach(iprp, func(box isoBox) bool {
		if box.kind == "ipma" {
			indexes = append(indexes, heifProperties(box.body, primary)...)
		}
		return true
	})
	turned := false
	for _, index := range indexes {
		property, found := isoNth(properties, index)
		if !found {
			continue
		}
		switch body := property.body; property.kind {
		case "ispe":
			if len(body) >= 12 {
				width, height = int(binary.BigEndian.Uint32(body[4:])), int(binary.BigEndian.Uint32(body[8:]))
			}
		case "clap":
			// The clean aperture's width and height, each a fraction; the offsets only place it.
			if len(body) >= 16 {
				if cropped := fraction(body[0:], body[4:]); cropped > 0 {
					width = cropped
				}
				if cropped := fraction(body[8:], body[12:]); cropped > 0 {
					height = cropped
				}
			}
		case "irot":
			// Quarter turns counter-clockwise; an odd count swaps width and height.
			if len(body) >= 1 {
				turned = body[0]&1 == 1
			}
		}
	}
	if width <= 0 || height <= 0 {
		return 0, 0, false
	}
	if turned {
		width, height = height, width
	}
	return width, height, true
}

// A clap's unsigned fraction, rounded to the nearest pixel; 0 for a zero denominator.
func fraction(numerator, denominator []byte) int {
	n, d := uint64(binary.BigEndian.Uint32(numerator)), uint64(binary.BigEndian.Uint32(denominator))
	if d == 0 {
		return 0
	}
	return int((n + d/2) / d)
}

// Whether an ftyp names a HEIF picture brand, as its major brand or a compatible one.
func heifBrand(ftyp []byte) bool {
	for at := 0; at+4 <= len(ftyp); at += 4 {
		if at == 4 { // the minor version
			continue
		}
		switch string(ftyp[at : at+4]) {
		case "mif1", "msf1", "heic", "heix", "heim", "heis", "hevc", "hevx", "avif", "avis":
			return true
		}
	}
	return false
}

// The property indexes (1-based, into ipco) an ipma box associates with the item, in order.
func heifProperties(ipma []byte, item uint32) []int {
	if len(ipma) < 8 {
		return nil
	}
	version, wide := ipma[0], ipma[3]&1 == 1
	entries := binary.BigEndian.Uint32(ipma[4:])
	size := 1
	if wide {
		size = 2
	}
	at := 8
	for ; entries > 0; entries-- {
		var id uint32
		if version < 1 {
			if at+2 > len(ipma) {
				return nil
			}
			id, at = uint32(binary.BigEndian.Uint16(ipma[at:])), at+2
		} else {
			if at+4 > len(ipma) {
				return nil
			}
			id, at = binary.BigEndian.Uint32(ipma[at:]), at+4
		}
		if at >= len(ipma) {
			return nil
		}
		count := int(ipma[at])
		at++
		if at+count*size > len(ipma) {
			return nil
		}
		if id != item {
			at += count * size
			continue
		}
		indexes := make([]int, 0, count)
		for ; count > 0; count-- {
			if wide {
				indexes = append(indexes, int(binary.BigEndian.Uint16(ipma[at:])&0x7FFF))
			} else {
				indexes = append(indexes, int(ipma[at]&0x7F))
			}
			at += size
		}
		return indexes
	}
	return nil
}

type isoBox struct {
	kind string
	body []byte
}

// Calls visit with each box laid end to end in an ISO base media block, up to the first that does not fit or until
// visit returns false.
func isoEach(data []byte, visit func(isoBox) bool) {
	for len(data) >= 8 {
		size, header := uint64(binary.BigEndian.Uint32(data)), uint64(8)
		switch size {
		case 0: // to the end
			size = uint64(len(data))
		case 1: // a 64-bit size follows the kind
			if len(data) < 16 {
				return
			}
			size, header = binary.BigEndian.Uint64(data[8:]), 16
		}
		if size < header || size > uint64(len(data)) {
			return
		}
		if !visit(isoBox{kind: string(data[4:8]), body: data[header:size]}) {
			return
		}
		data = data[size:]
	}
}

func isoFirst(data []byte) (isoBox, bool) {
	return isoNth(data, 1)
}

// The nth box (1-based) of a block.
func isoNth(data []byte, n int) (found isoBox, ok bool) {
	if n < 1 {
		return isoBox{}, false
	}
	isoEach(data, func(box isoBox) bool {
		n--
		if n == 0 {
			found, ok = box, true
		}
		return n > 0
	})
	return found, ok
}

// The body of the first box of the kind in a block, nil when there is none.
func isoChild(data []byte, kind string) (body []byte) {
	isoEach(data, func(box isoBox) bool {
		if box.kind == kind {
			body = box.body
			return false
		}
		return true
	})
	return body
}
