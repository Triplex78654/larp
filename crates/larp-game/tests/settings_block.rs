use larp_game::settings::{BLOCK_SIZE, Kind, SETTINGS, Target};

#[test]
fn settings_fields_fit_in_the_title_block() {
    for setting in SETTINGS {
        let check_field = |at: usize, width: usize| {
            assert!(
                at <= BLOCK_SIZE - width,
                "{}: {width}-byte field at {at:#x} exceeds {BLOCK_SIZE:#x}-byte block",
                setting.key,
            );
        };

        match setting.target {
            Target::Field { at, kind } => {
                let width = match kind {
                    Kind::Bool => 1,
                    Kind::U32 | Kind::I32 | Kind::F32 => 4,
                };
                check_field(at, width);
            }
            Target::OutputSize {
                width_at,
                height_at,
            } => {
                check_field(width_at, 4);
                check_field(height_at, 4);
            }
            // Scales object_detail_distance (0x524), grass_lod (0x518) and
            // small_cull_threshold (0x55c), all f32 fields of the block.
            Target::DrawScale => {
                for at in [0x518, 0x524, 0x55c] {
                    check_field(at, 4);
                }
            }
            target => assert!(
                !target.in_block(),
                "unhandled block target for {}",
                setting.key
            ),
        }
    }
}
