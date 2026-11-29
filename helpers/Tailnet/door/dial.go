package main

import (
	"context"
	"crypto/subtle"
	"encoding/hex"
	"errors"
	"io"
	"net"
	"net/netip"
	"strconv"
	"strings"
	"time"

	"tailscale.com/ipn/ipnstate"
)

// The dial door is how the server's own connections reach one of the owner's devices on the tailnet: the Hermes backend's, to a Hermes on another
// computer (owner, 2026-11-29). This node is in userspace, so the server has no route to a tailnet address of its own. It connects to this door on
// 127.0.0.1 instead, with the secret it gave on the door's input ("dial <hex>", commands), and the door connects through the node. The wire format is
// the phone's local door's (android/tailnet/door.go; TailnetDial.cs on the server's side): the secret, one byte giving the target's length, and the
// target ("host:port", host a tailnet address or a device's name); one byte answers, and after answerOpen the bytes pass both ways. Only the owner's
// own untagged devices are reached, by the rule that admits devices to the server (admit), and none from a tagged node, which can't tell whose
// a device is; so the server can't use it to reach anything else.

const (
	dialSecretLength = 32
	// maxDials bounds the connections passed on at once: the Hermes backend holds a few (a turn's stream, its checks).
	maxDials = 16
	// maxDialWaiting bounds the connections still to say who they are. Any program on the machine can open one, so they never take one of the places
	// above: only a connection that gave the secret does.
	maxDialWaiting = 32
)

// The answers, as TailnetAnswer names them.
const (
	answerOpen = iota
	answerOff
	answerSignedOut
	answerNoDevice
	answerNoConnection
	answerBusy
)

var (
	// dialPreambleWait is how long a connection may take to say who it is. A test shortens it.
	dialPreambleWait = 2 * time.Second
	// dialConnectWait bounds finding the device and opening the connection, inside the 9.5 s the server waits for an answer (TailnetDial.AnswerWait).
	dialConnectWait = 8 * time.Second
)

type dialDoor struct {
	secret   []byte
	listener net.Listener
	connect  func(ctx context.Context, host string, port uint16) (net.Conn, byte)
	slots    chan struct{}
	waiting  chan struct{}
}

func openDialDoor(secret []byte, connect func(ctx context.Context, host string, port uint16) (net.Conn, byte)) (*dialDoor, error) {
	if len(secret) != dialSecretLength {
		return nil, errors.New("the secret must be 32 bytes")
	}
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		return nil, err
	}
	d := &dialDoor{secret: append([]byte(nil), secret...), listener: listener, connect: connect, slots: make(chan struct{}, maxDials),
		waiting: make(chan struct{}, maxDialWaiting)}
	go d.serve()
	return d, nil
}

// dialSecret reads the secret of a "dial <hex>" line, or says it isn't one.
func dialSecret(line string) ([]byte, bool) {
	text, ok := strings.CutPrefix(line, "dial ")
	if !ok || len(text) != 2*dialSecretLength {
		return nil, false
	}
	secret, err := hex.DecodeString(text)
	return secret, err == nil
}

func (d *dialDoor) port() int { return d.listener.Addr().(*net.TCPAddr).Port }

func (d *dialDoor) close() error { return d.listener.Close() }

func (d *dialDoor) serve() {
	for {
		c, err := d.listener.Accept()
		if err != nil {
			if errors.Is(err, net.ErrClosed) {
				return
			}
			time.Sleep(50 * time.Millisecond)
			continue
		}
		select {
		case d.waiting <- struct{}{}:
			go d.pass(c)
		default:
			c.Close()
		}
	}
}

func (d *dialDoor) pass(c net.Conn) {
	host, port, ok := d.preamble(c)
	<-d.waiting
	if !ok {
		c.Close()
		return
	}
	select {
	case d.slots <- struct{}{}:
		defer func() { <-d.slots }()
	default:
		c.Write([]byte{answerBusy})
		c.Close()
		return
	}
	ctx, cancel := context.WithTimeout(context.Background(), dialConnectWait)
	far, answer := d.connect(ctx, host, port)
	cancel()
	if far == nil {
		if answer == answerOpen {
			answer = answerNoConnection
		}
		c.Write([]byte{answer})
		c.Close()
		return
	}
	if _, err := c.Write([]byte{answerOpen}); err != nil {
		c.Close()
		far.Close()
		return
	}
	splice(c, far)
}

// preamble reads the secret and the target, within dialPreambleWait. A wrong secret ends it with nothing said.
func (d *dialDoor) preamble(c net.Conn) (host string, port uint16, ok bool) {
	c.SetDeadline(time.Now().Add(dialPreambleWait))
	defer c.SetDeadline(time.Time{})
	head := make([]byte, dialSecretLength+1)
	if _, err := io.ReadFull(c, head); err != nil {
		return "", 0, false
	}
	if subtle.ConstantTimeCompare(head[:dialSecretLength], d.secret) != 1 || head[dialSecretLength] == 0 {
		return "", 0, false
	}
	target := make([]byte, head[dialSecretLength])
	if _, err := io.ReadFull(c, target); err != nil {
		return "", 0, false
	}
	host, portText, err := net.SplitHostPort(string(target))
	if err != nil || host == "" || strings.Contains(host, "/") {
		return "", 0, false
	}
	p, err := strconv.ParseUint(portText, 10, 16)
	if err != nil || p == 0 {
		return "", 0, false
	}
	return host, uint16(p), true
}

// findPeer is the device host names among the node's peers: by one of its tailnet addresses, or by its name (its MagicDNS name, whole or its first label,
// or the name it gave itself), with the address to connect to.
func findPeer(status *ipnstate.Status, host string) (*ipnstate.PeerStatus, netip.Addr, bool) {
	if addr, err := netip.ParseAddr(host); err == nil {
		addr = addr.Unmap()
		for _, peer := range status.Peer {
			if peer == nil {
				continue
			}
			for _, ip := range peer.TailscaleIPs {
				if ip == addr {
					return peer, addr, true
				}
			}
		}
		return nil, netip.Addr{}, false
	}
	name := strings.ToLower(strings.TrimSuffix(host, "."))
	for _, peer := range status.Peer {
		if peer == nil || len(peer.TailscaleIPs) == 0 {
			continue
		}
		dns := strings.ToLower(strings.TrimSuffix(peer.DNSName, "."))
		first := strings.SplitN(dns, ".", 2)[0]
		if dns == name || first == name || strings.EqualFold(peer.HostName, name) {
			addr := peer.TailscaleIPs[0]
			if v4 := firstV4(peer.TailscaleIPs); v4 != "" {
				addr = netip.MustParseAddr(v4)
			}
			return peer, addr, true
		}
	}
	return nil, netip.Addr{}, false
}

// dialTarget is the address to connect to for host, or the answer and, for a device refused, the log word why. A device that isn't the owner's is
// answered as no device at all.
func dialTarget(self *identity, status *ipnstate.Status, host string) (netip.Addr, byte, string) {
	if status.BackendState == "NeedsLogin" {
		return netip.Addr{}, answerSignedOut, ""
	}
	if self == nil || status.BackendState != "Running" {
		return netip.Addr{}, answerOff, ""
	}
	// A tagged node can't tell the owner's devices from anyone's (admit lets every untagged one in), so it reaches none: the way out is for the owner's.
	if self.tagged {
		return netip.Addr{}, answerNoDevice, "tagged_self"
	}
	peer, addr, found := findPeer(status, host)
	if !found {
		return netip.Addr{}, answerNoDevice, "no_device"
	}
	if allowed, why := admit(*self, identity{user: int64(peer.UserID), tagged: peer.Tags != nil && peer.Tags.Len() > 0}); !allowed {
		return netip.Addr{}, answerNoDevice, why
	}
	return addr, answerOpen, ""
}

// dialPeer connects to port on the owner's device host, through the node.
func (d *door) dialPeer(ctx context.Context, host string, port uint16) (net.Conn, byte) {
	status, err := d.status(ctx, true)
	if err != nil {
		return nil, answerOff
	}
	// Who this node is, from the status just read rather than the watch's last look: a node tagged since then must reach nobody now.
	var self *identity
	if status.Self != nil {
		self = &identity{user: int64(status.Self.UserID), tagged: status.Self.Tags != nil && status.Self.Tags.Len() > 0}
	}
	addr, answer, why := dialTarget(self, status, host)
	if why != "" {
		d.dialRefused.note("tailnet dial refused reason=" + why)
	}
	if answer != answerOpen {
		return nil, answer
	}
	conn, err := d.through(ctx, "tcp", netip.AddrPortFrom(addr, port).String())
	if err != nil {
		d.dialFailures.note("tailnet dial failed reason=connect")
		return nil, answerNoConnection
	}
	d.dialed.Add(1)
	return conn, answerOpen
}
