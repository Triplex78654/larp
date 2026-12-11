//! `LARP_HEAP_DIRECT` (on by default in the Triplex builds, `=0` turns it off; originally by Nipeno,
//! `RicerBoy/DropItLikeItsHot#289`, GPL-3.0): the fed heap's
//! card buffer in card memory the CPU maps (GPU_UPLOAD, `Shadow::fed_copy`),
//! and an announcement written into it in place where that is as safe as
//! the queued copy it replaces.
//!
//! The queued copy (`Feed::queue`) puts the bytes up on the copy queue just
//! ahead of the next submission, and every submission waits for the copy
//! queue (`Host::behind_copies`): 3.6 ms of the graphics queue's idle a
//! frame in the PR's test scene (RTX 4070 Ti SUPER, 2560x1440). Written in
//! place, the bytes need no copy and no wait.
//!
//! The cut. A queued copy goes with the first host submission that takes
//! the feed's copies after it was queued (`heapfeed::take_for_send` or
//! `send`, inside `Host::submit`, under the submission lock). Since 1.3 the
//! title's `ExecuteCommandLists` usually returns before that: its calls wait
//! in submit-ahead's line (`crate::submitahead`) or on a queue held at a
//! wait for a memory value (`crate::queue`), and `Host::submit` runs later
//! on `larp-submit-ahead`. So the moment that decides which submission sees
//! a queued copy is the host submission's cut, not the title's call. Writes
//! in place are numbered by the same moment: [`cut`] is called in every
//! `Host::submit` right after its last take of the feed's copies, under the
//! feed's lock, and it waits for the bytes of every write in place decided
//! before it. A write in place decided before submission `n`'s cut is seen
//! by `n` whole, exactly as a copy queued then would be.
//!
//! Per [`SPAN`]-byte stripe of the heap, two marks, each a host submission
//! number:
//! - `COPY`: the submission whose cut took the newest queued copy into the
//!   stripe, or [`PENDING`] while that copy waits for a cut. Its copy has run
//!   once that submission has finished (`crate::host::finished`). Until then
//!   a write in place could be overwritten by that older copy, so the stripe
//!   is queued.
//! - `DIRECT`: the first submission that can see the stripe's newest write
//!   in place: the one after the newest cut when the write was decided. While
//!   that submission is cut and not finished, a write in place could change
//!   bytes it reads, so the stripe is queued instead, as today: its copy goes
//!   with the next cut.
//!
//! Title submissions waiting in submit-ahead's line (or held at a memory
//! wait) are not counted as in flight, on purpose: none of them is cut yet,
//! so a write in place before their cut reaches each of them whole, and the
//! queued copy that would replace it would be taken by the very same cut and
//! reach the same submission. The line counts the writes in place made while
//! such calls waited ([`line`]).
//!
//! Needs GPU upload heaps: Windows 11 24H2 or later with a large BAR (on
//! 22H2 and 23H2 the runtime has none, and the heap is fed through the copy
//! queue whatever the switch says).

use std::sync::OnceLock;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed, Ordering::Release, Ordering::SeqCst};

/// Bytes of a stripe: the heap's title range is cut into stripes of this
/// size from address 0.
const SPAN: usize = 64 << 10;

/// `LARP_HEAP_STRIPE_KB`: the stripe's KiB, a power of two from 1 to 64; anything else (and
/// unset) [`SPAN`]. A narrower stripe lets a copy waiting for its cut, or a write seen by a
/// submission in flight, hold back fewer of the heap's bytes around it: the writes near it
/// that would be queued behind it go in place.
fn stripe_from_env(value: Option<&str>) -> usize {
    match value.and_then(|v| v.trim().parse::<usize>().ok()) {
        Some(kb) if (1..=64).contains(&kb) && kb.is_power_of_two() => kb << 10,
        _ => SPAN,
    }
}

/// [`stripe_from_env`] of this run.
fn stripe() -> usize {
    static STRIPE: OnceLock<usize> = OnceLock::new();
    *STRIPE.get_or_init(|| stripe_from_env(std::env::var("LARP_HEAP_STRIPE_KB").ok().as_deref()))
}

/// `LARP_HEAP_DIRECT` (on by default in the Triplex builds, A/B 2026-12-11: +1.7 fps
/// with `LARP_OBJECT_DIRECT`; `=0` or `=off` turns it off): whether the fed heap is
/// requested in CPU-mapped card memory (`D3D12_HEAP_TYPE_GPU_UPLOAD`). Hosts without
/// GPU upload heaps fall back to the copy queue regardless. Read once.
pub(crate) fn wanted() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    crate::perf_flags::env_bool(&ON, "LARP_HEAP_DIRECT", "fed heap written in place in card memory the CPU maps")
}

/// Whether the fed heap may be made in CPU-mapped card memory: requires
/// D3D12 GPU upload heap support (`D3D12_FEATURE_D3D12_OPTIONS16::GPUUploadHeapSupported`).
pub(crate) fn mapped_heap_allowed(upload_heaps: bool) -> bool {
    upload_heaps
}

/// A stripe's `COPY` mark while its newest queued copy waits for a cut.
const PENDING: u64 = u64::MAX;

/// Whether a write in place is safe for a stripe whose marks are `copy` and
/// `direct`, with submissions up to `cut` cut and up to `finished` done.
pub(crate) fn may_write(copy: u64, direct: u64, finished: u64, cut: u64) -> bool {
    let copy_landed = copy <= finished;
    let seen_in_flight = direct > finished && direct <= cut;
    copy_landed && !seen_in_flight
}

/// Why a range may not be written in place ([`Marks::check`]).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Verdict {
    InPlace,
    /// A queued copy into a stripe has not run (or not been cut).
    CopyPending,
    /// A submission in flight is the first to see a stripe's newest write in place.
    InFlight,
}

/// The two marks of every stripe of the heap.
struct Marks {
    /// Bytes of a stripe.
    span: usize,
    copy: Box<[AtomicU64]>,
    direct: Box<[AtomicU64]>,
}

impl Marks {
    /// For a heap of `heap_len` bytes whose first fill is queued: every
    /// stripe ([`SPAN`] bytes) waits for its cut.
    #[cfg(test)]
    fn new(heap_len: usize) -> Marks {
        Marks::with_span(heap_len, SPAN)
    }

    /// [`Marks::new`] with stripes of `span` bytes (a power of two).
    fn with_span(heap_len: usize, span: usize) -> Marks {
        let stripes = heap_len.div_ceil(span);
        Marks {
            span,
            copy: (0..stripes).map(|_| AtomicU64::new(PENDING)).collect(),
            direct: (0..stripes).map(|_| AtomicU64::new(0)).collect(),
        }
    }

    fn stripes_of(&self, from: usize, to: usize) -> std::ops::RangeInclusive<usize> {
        from / self.span..=(to - 1) / self.span
    }

    /// Heap offsets `[from, to)` (`from < to`) against submissions cut up to
    /// `cut` and finished up to `finished`.
    fn check(&self, from: usize, to: usize, finished: u64, cut: u64) -> Verdict {
        let mut verdict = Verdict::InPlace;
        for s in self.stripes_of(from, to) {
            let (Some(c), Some(d)) = (self.copy.get(s), self.direct.get(s)) else { return Verdict::CopyPending };
            let (c, d) = (c.load(Relaxed), d.load(Relaxed));
            if !may_write(c, d, finished, cut) {
                if c > finished {
                    return Verdict::CopyPending;
                }
                verdict = Verdict::InFlight;
            }
        }
        verdict
    }

    /// `[from, to)` written in place with submissions up to `cut` cut: the
    /// next one is the first to see it.
    fn wrote(&self, from: usize, to: usize, cut: u64) {
        for s in self.stripes_of(from, to) {
            if let Some(d) = self.direct.get(s) {
                d.fetch_max(cut + 1, Relaxed);
            }
        }
    }

    /// `[from, to)` queued for a copy: pending until a cut takes it.
    fn queued(&self, from: usize, to: usize) {
        for s in self.stripes_of(from, to) {
            if let Some(c) = self.copy.get(s) {
                c.store(PENDING, Relaxed);
            }
        }
    }

    /// Submission `number`'s cut took the copies into `[at, at + len)` of
    /// `ranges`: every copy queued so far (a take empties the feed's list, all
    /// under its lock), so each stripe's newest copy is among them.
    fn sent(&self, ranges: impl Iterator<Item = (u64, u64)>, number: u64) {
        for (at, len) in ranges.filter(|&(_, len)| len > 0) {
            for s in self.stripes_of(at as usize, (at + len) as usize) {
                if let Some(c) = self.copy.get(s) {
                    c.store(number, Relaxed);
                }
            }
        }
    }
}

static MARKS: OnceLock<Marks> = OnceLock::new();

/// The newest host submission past its cut ([`cut_locked`]). Set under the
/// feed's lock.
static CUT: AtomicU64 = AtomicU64::new(0);

/// Raised at each cut, under the feed's lock; writes in place decided under
/// it are counted in [`WRITING`] by its parity until their bytes are written.
static EPOCH: AtomicU64 = AtomicU64::new(0);
static WRITING: [AtomicU64; 2] = [const { AtomicU64::new(0) }; 2];

/// Writes in place and bytes; announcements queued instead because of a
/// mark (copy pending, submission in flight) and bytes; writes in place made
/// while title calls waited in submit-ahead's line; since the last line.
static COUNTS: [AtomicU64; 7] = [const { AtomicU64::new(0) }; 7];

/// Whether writes in place are in use (the heap is in card memory the CPU
/// maps and was filled): one load.
pub(super) fn in_use() -> bool {
    MARKS.get().is_some()
}

/// The heap's `heap_len` bytes went up whole by a queued copy (the first
/// fill): every stripe waits for its cut.
pub(super) fn start(heap_len: usize) {
    let span = stripe();
    if span != SPAN {
        tracing::info!(stripe_kib = span >> 10, "the fed heap's writes in place: stripes of LARP_HEAP_STRIPE_KB");
    }
    let _ = MARKS.set(Marks::with_span(heap_len, span));
}

/// Heap offsets `[from, to)` (`from < to`): whether they may be written in
/// place now. Under the feed's lock. Counted.
pub(super) fn may(from: usize, to: usize) -> bool {
    let Some(m) = MARKS.get() else { return false };
    let verdict = m.check(from, to, crate::host::finished(), CUT.load(Relaxed));
    let bytes = (to - from) as u64;
    match verdict {
        Verdict::InPlace => {}
        Verdict::CopyPending => {
            COUNTS[2].fetch_add(1, Relaxed);
            COUNTS[3].fetch_add(bytes, Relaxed);
        }
        Verdict::InFlight => {
            COUNTS[4].fetch_add(1, Relaxed);
            COUNTS[5].fetch_add(bytes, Relaxed);
        }
    }
    verdict == Verdict::InPlace
}

/// Heap offsets `[from, to)` are to be written in place: marked, under the
/// feed's lock.
pub(super) fn wrote(from: usize, to: usize) {
    COUNTS[0].fetch_add(1, Relaxed);
    COUNTS[1].fetch_add((to - from) as u64, Relaxed);
    if let Some(m) = MARKS.get() {
        m.wrote(from, to, CUT.load(Relaxed));
    }
}

/// Heap offsets `[from, to)` were queued for a copy. Under the feed's lock.
pub(super) fn queued(from: usize, to: usize) {
    if let Some(m) = MARKS.get() {
        m.queued(from, to);
    }
}

/// Submission `number`'s take of the queued copies (heap offsets `at..at +
/// len`). Under the feed's lock.
pub(super) fn sent(queued: &[super::Queued], number: u64) {
    if let Some(m) = MARKS.get() {
        m.sent(queued.iter().map(|q| (q.at, q.len)), number);
    }
}

/// `n` writes in place decided under the feed's lock (held): counted until
/// their bytes are written ([`written`]); the epoch to give it.
pub(super) fn writing(n: usize) -> u64 {
    let epoch = EPOCH.load(Relaxed);
    WRITING[(epoch & 1) as usize].fetch_add(n as u64, Release);
    epoch
}

/// The `n` writes of `epoch` ([`writing`]) have their bytes in the card
/// buffer. The fence drains the processor's write-combining buffers first.
pub(super) fn written(epoch: u64, n: usize) {
    std::sync::atomic::fence(std::sync::atomic::Ordering::SeqCst);
    WRITING[(epoch & 1) as usize].fetch_sub(n as u64, Release);
}

/// Submission `number` is past its last take of the feed's copies, under the
/// feed's lock (held when the heap is written in place; with buffer objects'
/// writes in place alone, not needed: theirs are decided under their own
/// lock and written inside the close's call): from here on a write in place
/// is first seen by the next one. The epoch whose writes the cut waits for
/// ([`wait_written`]).
pub(super) fn cut_locked(number: u64) -> u64 {
    CUT.fetch_max(number, Relaxed);
    // Sequentially consistent, as the look at the count after it (`wait_written`), against
    // [`writing_outside`]'s count and second look at the epoch.
    EPOCH.fetch_add(1, SeqCst)
}

/// The epoch now ([`EPOCH`]), read before a write in place is decided outside
/// the feed's lock ([`writing_outside`]).
pub(super) fn epoch_now() -> u64 {
    EPOCH.load(SeqCst)
}

/// One write in place decided outside the feed's lock, as a buffer object's
/// close decides under `OWNED_SENDS` (`crate::shadow::objdirect`), at `epoch`
/// ([`epoch_now`], read before the decision): counted in [`WRITING`] as the
/// feed's are ([`writing`]), so that the next cut waits for its bytes; unless
/// a cut raised the epoch meanwhile: then not counted and false, and the
/// caller queues its upload as before. The count comes before the second look
/// at the epoch, and a cut raises the epoch before it looks at the count, all
/// sequentially consistent: one of the two sees the other.
pub(super) fn writing_outside(epoch: u64) -> bool {
    counted_outside(&EPOCH, &WRITING, epoch)
}

fn counted_outside(epochs: &AtomicU64, writing: &[AtomicU64; 2], epoch: u64) -> bool {
    let slot = &writing[(epoch & 1) as usize];
    slot.fetch_add(1, SeqCst);
    if epochs.load(SeqCst) == epoch {
        return true;
    }
    slot.fetch_sub(1, SeqCst);
    false
}

/// The newest host submission past its cut ([`cut_locked`]).
pub(super) fn cut_now() -> u64 {
    CUT.load(Relaxed)
}

/// Waits until the writes in place of `epoch` (decided before its cut) have
/// their bytes in the card buffer: a short spin, then yields. The feed's
/// lock is not held.
pub(super) fn wait_written(epoch: u64) {
    let writing = &WRITING[(epoch & 1) as usize];
    for _ in 0..2_000 {
        if writing.load(SeqCst) == 0 {
            return;
        }
        std::hint::spin_loop();
    }
    while writing.load(SeqCst) != 0 {
        std::thread::yield_now();
    }
}

/// The meter's line (`heapfeed::line`), when in use.
pub(super) fn line(frames: f64) {
    let c: [u64; 7] = std::array::from_fn(|i| COUNTS[i].swap(0, Relaxed));
    if MARKS.get().is_none() {
        return;
    }
    let all = c[0] + c[2] + c[4];
    tracing::info!(
        "the fed graphics heap written in place (LARP_HEAP_DIRECT=1) per frame: {:.0} ranges ({:.2} MB); \
         queued instead, a copy into the stripe still pending {:.1} ({:.3} MB), \
         the stripe seen by a submission in flight {:.1} ({:.3} MB); {:.2} % in place",
        c[0] as f64 / frames,
        c[1] as f64 / 1e6 / frames,
        c[2] as f64 / frames,
        c[3] as f64 / 1e6 / frames,
        c[4] as f64 / frames,
        c[5] as f64 / 1e6 / frames,
        if all == 0 { 0.0 } else { 100.0 * c[0] as f64 / all as f64 },
    );
}

#[cfg(test)]
mod tests {
    use super::{Marks, PENDING, SPAN, Verdict, mapped_heap_allowed, may_write, stripe_from_env};

    /// `LARP_HEAP_STRIPE_KB`: a power of two from 1 to 64 KiB; anything else is today's 64.
    #[test]
    fn the_stripe_is_a_power_of_two_up_to_64_kib_else_64() {
        assert_eq!(stripe_from_env(None), 64 << 10);
        assert_eq!(stripe_from_env(Some("4")), 4 << 10);
        assert_eq!(stripe_from_env(Some(" 16 ")), 16 << 10);
        assert_eq!(stripe_from_env(Some("1")), 1 << 10);
        assert_eq!(stripe_from_env(Some("3")), 64 << 10);
        assert_eq!(stripe_from_env(Some("128")), 64 << 10);
        assert_eq!(stripe_from_env(Some("0")), 64 << 10);
        assert_eq!(stripe_from_env(Some("x")), 64 << 10);
    }

    /// A copy waiting for its cut holds back its own stripe only: with 4 KiB stripes a write
    /// 4 KiB further on goes in place, where with the 64 KiB stripe the same write waits too.
    #[test]
    fn a_narrower_stripe_keeps_a_pending_copy_from_holding_back_its_neighbours() {
        let narrow = Marks::with_span(SPAN, 4 << 10);
        let wide = Marks::new(SPAN);
        for m in [&narrow, &wide] {
            m.sent([(0, SPAN as u64)].into_iter(), 10);
            m.queued(100, 200);
            assert_eq!(m.check(100, 200, 10, 10), Verdict::CopyPending);
        }
        assert_eq!(narrow.check(4 << 10, (4 << 10) + 64, 10, 10), Verdict::InPlace);
        assert_eq!(wide.check(4 << 10, (4 << 10) + 64, 10, 10), Verdict::CopyPending);
    }

    /// A range across stripes is checked in each: with 4 KiB stripes, one that reaches into
    /// a stripe seen by a submission in flight waits, and one in another stripe does not.
    #[test]
    fn a_range_across_narrow_stripes_is_checked_in_each() {
        let m = Marks::with_span(SPAN, 4 << 10);
        m.sent([(0, SPAN as u64)].into_iter(), 1);
        // written in place before submission 8's cut: 8 sees stripe 2 (8 KiB..12 KiB)
        m.wrote(9 << 10, (9 << 10) + 32, 7);
        assert_eq!(m.check(0, 64, 7, 8), Verdict::InPlace);
        assert_eq!(m.check((7 << 10) + 1000, (8 << 10) + 1000, 7, 8), Verdict::InFlight);
    }

    #[test]
    fn a_pending_copy_keeps_the_stripe_queued() {
        // Copy cut by submission 10; 9 finished: not yet run.
        assert!(!may_write(10, 0, 9, 9));
        assert!(!may_write(10, 0, 9, 12));
        // 10 finished: the copy has run.
        assert!(may_write(10, 0, 10, 12));
        // Not cut yet: never landed, whatever has finished.
        assert!(!may_write(PENDING, 0, u64::MAX - 1, u64::MAX - 1));
    }

    #[test]
    fn a_submission_in_flight_that_sees_the_stripe_keeps_it_queued() {
        // Written in place for submission 7, which is cut (7) and not finished (6).
        assert!(!may_write(0, 7, 6, 7));
        // Not yet cut (waiting in submit-ahead's line, say): more writes for it are fine.
        assert!(may_write(0, 7, 6, 6));
        // Finished: fine.
        assert!(may_write(0, 7, 7, 9));
    }

    #[test]
    fn a_write_decided_outside_the_lock_is_counted_unless_a_cut_came_between() {
        use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
        let epochs = AtomicU64::new(4);
        let writing = [AtomicU64::new(0), AtomicU64::new(0)];
        // No cut since the epoch was read: counted (epoch 4, slot 0).
        assert!(super::counted_outside(&epochs, &writing, 4));
        assert_eq!((writing[0].load(Relaxed), writing[1].load(Relaxed)), (1, 0));
        // A cut raised the epoch after the decision read it: not counted.
        epochs.store(5, Relaxed);
        assert!(!super::counted_outside(&epochs, &writing, 4));
        assert_eq!((writing[0].load(Relaxed), writing[1].load(Relaxed)), (1, 0));
    }

    #[test]
    fn untouched_stripes_are_written_in_place() {
        assert!(may_write(0, 0, 0, 0));
        assert!(may_write(3, 2, 5, 8));
    }

    #[test]
    fn a_copy_not_cut_yet_holds_past_finished_submissions() {
        let m = Marks::new(4 * SPAN);
        m.sent([(0, 4 * SPAN as u64)].into_iter(), 10);
        m.queued(SPAN + 5, SPAN + 9);
        assert_eq!(m.check(SPAN, SPAN + 16, 11, 11), Verdict::CopyPending);
        assert_eq!(m.check(0, 16, 11, 11), Verdict::InPlace);
        m.sent([((SPAN + 5) as u64, 4)].into_iter(), 12);
        assert_eq!(m.check(SPAN, SPAN + 16, 11, 12), Verdict::CopyPending);
        assert_eq!(m.check(SPAN, SPAN + 16, 12, 12), Verdict::InPlace);
        // A range over two stripes is held by either.
        assert_eq!(m.check(SPAN - 4, SPAN + 4, 11, 12), Verdict::CopyPending);
    }

    #[test]
    fn the_first_fill_holds_every_stripe_until_it_has_run() {
        let m = Marks::new(3 * SPAN + 1);
        assert_eq!(m.check(0, 1, 50, 50), Verdict::CopyPending);
        assert_eq!(m.check(3 * SPAN, 3 * SPAN + 1, 50, 50), Verdict::CopyPending);
        m.sent([(0, (3 * SPAN + 1) as u64)].into_iter(), 51);
        assert_eq!(m.check(0, 3 * SPAN + 1, 50, 51), Verdict::CopyPending);
        assert_eq!(m.check(0, 3 * SPAN + 1, 51, 51), Verdict::InPlace);
        // Past the heap: not in place.
        assert_eq!(m.check(4 * SPAN, 4 * SPAN + 1, 51, 51), Verdict::CopyPending);
    }

    #[test]
    fn a_write_in_place_holds_its_stripe_while_its_first_viewer_runs() {
        let m = Marks::new(2 * SPAN);
        m.sent([(0, 2 * SPAN as u64)].into_iter(), 1);
        // Written with submissions cut up to 7: 8 sees it first.
        m.wrote(10, 20, 7);
        // 8 not cut (its call waits in submit-ahead's line): still in place.
        assert_eq!(m.check(0, 30, 7, 7), Verdict::InPlace);
        // 8 cut and running: queued.
        assert_eq!(m.check(0, 30, 7, 8), Verdict::InFlight);
        // The other stripe is free.
        assert_eq!(m.check(SPAN, SPAN + 30, 7, 8), Verdict::InPlace);
        // 8 finished.
        assert_eq!(m.check(0, 30, 8, 9), Verdict::InPlace);
        // A copy queued meanwhile wins over the in-flight reason.
        m.wrote(10, 20, 9);
        m.queued(0, 4);
        assert_eq!(m.check(0, 30, 9, 10), Verdict::CopyPending);
    }

    #[test]
    fn the_first_viewer_is_the_queued_copys_submission_under_submit_ahead() {
        let m = Marks::new(SPAN);
        let mut x = 0x2545_F491_4F6C_DD1Du64;
        let (mut cut, mut calls) = (0u64, 0u64);
        let mut line: std::collections::VecDeque<u64> = std::collections::VecDeque::new();
        let mut waiting: Vec<(u64, Option<u64>)> = Vec::new();
        let mut seen_by_waiting_call = 0;
        for _ in 0..20_000 {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            match x % 7 {
                0 | 1 => {
                    calls += 1;
                    line.push_back(calls);
                }
                2..=4 if !line.is_empty() || x.is_multiple_of(5) => {
                    let call = line.pop_front();
                    cut += 1;
                    for (marked, oldest) in waiting.drain(..) {
                        assert_eq!(marked, cut, "the queued copy would go with cut {cut}");
                        if oldest.is_some() {
                            assert_eq!(call, oldest, "a call made before the write gets its bytes");
                            seen_by_waiting_call += 1;
                        }
                    }
                }
                _ => {
                    m.wrote(0, 8, cut);
                    waiting.push((m.direct[0].load(std::sync::atomic::Ordering::Relaxed), line.front().copied()));
                }
            }
        }
        assert!(seen_by_waiting_call > 0);
    }

    #[test]
    fn no_upload_heaps_falls_back_to_the_copy_queue() {
        assert!(!mapped_heap_allowed(false));
        assert!(mapped_heap_allowed(true));
    }
}
