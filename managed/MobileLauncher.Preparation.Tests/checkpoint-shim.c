#include <string.h>

/* Only the test's single preparation worker writes; the test reads after joining it. */
static char checkpoints[256][192];
static int checkpoint_count;

void tml_ios_runtime_checkpoint(const char *stage) {
    if (stage && checkpoint_count < 256) {
        strncpy(checkpoints[checkpoint_count], stage, sizeof(checkpoints[0]) - 1);
        checkpoints[checkpoint_count][sizeof(checkpoints[0]) - 1] = '\0';
        ++checkpoint_count;
    }
}

void tml_test_reset_checkpoints(void) { checkpoint_count = 0; }
int tml_test_checkpoint_count(void) { return checkpoint_count; }
const char *tml_test_checkpoint_at(int index) {
    return index >= 0 && index < checkpoint_count ? checkpoints[index] : "";
}
