//! CapsLock held as a modifier, for the quickbar's CapsLock set (`managed/Services/Quickbar/QuickbarService.Caps.cs`): the
//! key's own events, in the order the game handles them, turned into "held now"; and, frame by frame, whether to tap the key
//! once so that capitals are as they were.
//!
//! The key switches capitals at its press. Once a hold has served, by a chord or by being too long for a tap, capitals are
//! compared with what they were before it, and the key is tapped where they differ. A quick tap with no chord stays the plain
//! CapsLock key, and that is all the tap's own two events are when they come back through the same pump.

/// A hold this long, even with no chord, was meant for the set and not for capitals.
pub const TAP_MS: u64 = 300;
/// A held key that has been up this long is up, though its release was never told.
pub const LOST_MS: u64 = 500;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct CapsHold {
    held: bool,
    used: bool,
    down_at: u64,
    /// The first frame that found the held key up (0: none did).
    up_since: u64,
    /// A hold that served is over, and capitals are still to be compared.
    served: bool,
    /// Capitals the way the player has them, and the way the window last heard.
    wanted: bool,
    heard: bool,
}

impl CapsHold {
    pub const fn new() -> Self {
        Self { held: false, used: false, down_at: 0, up_since: 0, served: false, wanted: false, heard: false }
    }

    /// The key went down: a first press, never an auto-repeat. `takes`: the set is up and nothing is taking typing.
    pub fn press(&mut self, now: u64, takes: bool) {
        self.held = takes;
        self.used = false;
        self.down_at = now;
        self.up_since = 0;
    }

    /// The key came up, or the window lost the keyboard, which reads the same.
    pub fn release(&mut self, now: u64) {
        self.served |= core::mem::take(&mut self.held) && (self.used || now.saturating_sub(self.down_at) >= TAP_MS);
    }

    /// A chord fired with the key held.
    pub fn chord(&mut self) {
        self.used |= self.held;
    }

    /// The set went away, so the release may never be seen: a hold under way has served.
    pub fn forget(&mut self) {
        self.served |= core::mem::take(&mut self.held);
    }

    /// Once a frame. `busy`: the key itself is down, whoever has the keyboard, or the window has key events still to handle.
    /// `on`: capitals as the window last heard, which is old news while another has the keyboard. True: tap the key now.
    pub fn frame(&mut self, now: u64, busy: bool, on: bool) -> bool {
        if busy {
            // Windows takes a tap of a key that is down for a repeat, which switches nothing; and with a press still to be handled
            // the window has not heard how capitals stand.
            self.up_since = 0;
            return false;
        }
        if self.held {
            if self.up_since == 0 {
                self.up_since = now;
            } else if now.saturating_sub(self.up_since) >= LOST_MS {
                self.release(now);
            }
        }
        if self.held {
            return false;
        }
        let tap = core::mem::take(&mut self.served) && on != self.wanted;
        if !tap && on != self.heard {
            self.wanted = on;
        }
        self.heard = on;
        tap
    }

    /// A hold that served is over, and [`Self::frame`] has not looked at capitals yet.
    pub const fn served(&self) -> bool {
        self.served
    }

    pub const fn held(&self) -> bool {
        self.held
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::VecDeque;

    #[test]
    fn a_hold_serves_by_a_chord_or_by_its_length() {
        let mut c = CapsHold::new();
        c.press(1_000, true);
        assert!(c.held() && !c.frame(1_005, true, true));
        c.release(1_000 + TAP_MS - 1);
        assert!(!c.held() && !c.served() && !c.frame(1_400, false, true), "a quick tap is the plain key: capitals stay switched");
        c.press(3_000, true);
        c.chord();
        c.release(3_050);
        assert!(c.served() && c.frame(3_060, false, false), "and that is what a chord puts back");
        assert!(!c.served() && !c.frame(3_070, false, true), "once");
        c.press(9_000, true);
        c.release(9_000 + TAP_MS);
        assert!(c.served(), "a hold was for the set, chord or not");
    }

    #[test]
    fn typing_keeps_the_plain_key_however_long() {
        let mut c = CapsHold::new();
        c.press(1_000, false);
        assert!(!c.held());
        c.chord();
        c.release(9_000);
        assert!(!c.served() && !c.frame(9_010, false, true));
    }

    #[test]
    fn a_hold_the_set_goes_away_under_has_served() {
        let mut c = CapsHold::new();
        c.press(1_000, true);
        c.forget();
        assert!(!c.held() && c.served());
        assert!(!c.frame(2_000, true, true), "not while the key is still down");
        assert!(c.frame(60_000, false, true), "however long nobody came to look");
        c.forget();
        assert!(!c.served(), "nothing held, nothing to put back");
    }

    #[test]
    fn a_release_nobody_told_ends_the_hold_all_the_same() {
        let mut c = CapsHold::new();
        c.press(1_000, true);
        assert!(!c.frame(5_000, true, true) && c.held(), "held for seconds");
        assert!(!c.frame(5_010, false, true) && c.held(), "up: its release is on the way");
        assert!(!c.frame(5_010 + LOST_MS - 1, false, true) && c.held());
        assert!(c.frame(5_010 + LOST_MS, false, true) && !c.held(), "or was lost");
    }

    enum Ev {
        Caps { down: bool, on: bool },
        Chord,
        /// The window has the keyboard back and hears how capitals stand.
        Told { on: bool },
        /// It lost the keyboard: every key it knew down reads as released.
        Lost,
    }

    /// A keyboard, Windows' own state of the key, and a game that handles events late and in lumps. Windows switches capitals
    /// at a press only when the key was up; the window hears of capitals with its events, and of none while another has the
    /// keyboard.
    #[derive(Default)]
    struct Desk {
        now: u64,
        down: bool,
        on: bool,
        focus: bool,
        heard: bool,
        queue: VecDeque<Ev>,
        hold: CapsHold,
        taps: u32,
        /// Chords pressed with the key held that fired as if it were not.
        astray: u32,
    }

    impl Desk {
        fn caps(&mut self, down: bool) {
            self.on ^= down && !self.down;
            self.down = down;
            if self.focus {
                self.queue.push_back(Ev::Caps { down, on: self.on });
            }
        }

        fn focus(&mut self, gained: bool) {
            self.focus = gained;
            self.queue.push_back(if gained { Ev::Told { on: self.on } } else { Ev::Lost });
        }

        fn pump(&mut self) {
            while let Some(ev) = self.queue.pop_front() {
                match ev {
                    Ev::Caps { down, on } => {
                        self.heard = on;
                        if down {
                            self.hold.press(self.now, true);
                        } else {
                            self.hold.release(self.now);
                        }
                    }
                    Ev::Chord if self.hold.held() => self.hold.chord(),
                    Ev::Chord => self.astray += 1,
                    Ev::Told { on } => self.heard = on,
                    Ev::Lost => self.hold.release(self.now),
                }
            }
        }

        fn frame(&mut self) {
            if self.hold.frame(self.now, self.down || !self.queue.is_empty(), self.heard) {
                self.taps += 1;
                self.caps(true);
                self.caps(false);
            }
        }

        /// Let `ms` go by; the game handles its events every `every` ms and looks at the key `late` ms after.
        fn wait(&mut self, ms: u64, every: u64, late: u64) {
            for _ in 0..ms {
                self.now += 1;
                if self.now % every == 0 {
                    self.pump();
                }
                if self.now % every == late {
                    self.frame();
                }
            }
        }
    }

    /// Whatever the player does between two holds, and however late the game is: every chord fires with the key held, and in the
    /// end capitals are as they were, by no more than one tap a hold.
    #[test]
    fn capitals_are_as_before_and_every_chord_counts() {
        let mut played = 0;
        for start in [false, true] {
            for holds in 1..=4u32 {
                for (gap, every) in [20u64, 60, 130, 400].into_iter().flat_map(|g| [8u64, 50, 170, 700].map(|e| (g, e))) {
                    for late in [0, every - 1] {
                        for leaves_at in [None, Some(12u64), Some(45)] {
                            let mut d = Desk { on: start, heard: start, focus: true, now: 10_000, ..Desk::default() };
                            d.wait(1_500, every, late);
                            for _ in 0..holds {
                                d.caps(true);
                                d.wait(10, every, late);
                                d.queue.push_back(Ev::Chord);
                                d.wait(leaves_at.unwrap_or(30), every, late);
                                if leaves_at.is_some() {
                                    d.focus(false);
                                    d.wait(900, every, late); // on another window with the key still down
                                }
                                d.caps(false);
                                if leaves_at.is_some() {
                                    d.wait(1_500, every, late);
                                    d.focus(true);
                                }
                                d.wait(gap, every, late);
                            }
                            d.wait(4_000, every, late);
                            let case = format!(
                                "{holds} holds {gap} ms apart, events every {every} ms, looked at {late} ms after, window left {leaves_at:?}, capitals {start}"
                            );
                            assert_eq!(d.astray, 0, "{case}: chords that missed the set");
                            assert_eq!(d.on, start, "{case}: capitals");
                            assert!(d.taps <= holds && !d.hold.held() && !d.hold.served(), "{case}: {} taps", d.taps);
                            played += 1;
                        }
                    }
                }
            }
        }
        assert_eq!(played, 2 * 4 * 16 * 2 * 3);
    }
}
