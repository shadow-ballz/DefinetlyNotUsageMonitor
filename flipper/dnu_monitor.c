#include <furi.h>
#include <furi_hal_bt.h>
#include <gui/gui.h>
#include <bt/bt_service/bt.h>
#include <profiles/serial_profile.h>
#include <notification/notification_messages.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define DNU_TAG         "DNU"
#define DNU_RX_BUF_SIZE 128
#define DNU_HELLO_LINE  "DNU 1\n"
#define DNU_SYNC_LINE   "SYNC\n"
#define DNU_NEXT_LINE   "NEXT\n"
#define DNU_PREV_LINE   "PREV\n"

static const NotificationMessage dnu_idle_brightness = {
    .type = NotificationMessageTypeForceDisplayBrightnessSetting,
    .data.forced_settings.display_brightness = 0.24f,
};

static const NotificationSequence dnu_idle_floor_seq = {
    &dnu_idle_brightness,
    &message_display_backlight_enforce_on,
    NULL,
};

typedef struct {
    bool has_data;
    char provider[12];
    int16_t primary_used;
    int16_t secondary_used;
    uint32_t primary_reset_s;
    uint32_t secondary_reset_s;
    bool primary_no_reset;
    bool secondary_no_reset;
    uint32_t primary_mins;
    uint32_t secondary_mins;
    uint32_t received_tick;
} DnuQuotaState;

typedef struct {
    Gui* gui;
    NotificationApp* notifications;
    ViewPort* view_port;
    FuriMessageQueue* input_queue;
    FuriMutex* mutex;
    Bt* bt;
    FuriHalBleProfileBase* ble_profile;
    bool ble_ready;
    uint32_t started_tick;
    volatile bool connected;
    volatile bool host_synced;
    volatile bool api_error;
    volatile bool show_remaining;
    volatile bool waiting_reply;
    volatile bool hello_pending;
    volatile bool reclaim_serial;
    uint32_t connect_tick;
    uint32_t sync_tick;
    DnuQuotaState quota;
    char rx_buf[DNU_RX_BUF_SIZE];
    size_t rx_len;
    bool rx_overflow;
} DnuMonitorApp;

static uint32_t dnu_clamp_u32(long value, long max_value) {
    if(value < 0) return 0;
    if(value > max_value) return (uint32_t)max_value;
    return (uint32_t)value;
}

static bool dnu_read_tag(const char** cursor, char* out, size_t out_size) {
    const char* p = *cursor;
    while(*p == ' ') p++;
    size_t len = 0;
    while(*p && *p != ' ' && *p != '\r') {
        unsigned char ch = (unsigned char)*p;
        if(ch < 0x21 || ch > 0x7e) return false;
        if(len + 1 >= out_size) return false;
        out[len++] = (char)ch;
        p++;
    }
    if(len == 0) return false;
    out[len] = '\0';
    *cursor = p;
    return true;
}

static void dnu_parse_line(DnuMonitorApp* app, const char* line) {
    if(strcmp(line, "PING") == 0) {
        app->hello_pending = true;
        return;
    }

    if(strncmp(line, "ERR ", 4) == 0) {
        char tag[12];
        const char* p = line + 4;
        if(!dnu_read_tag(&p, tag, sizeof(tag))) return;
        while(*p == ' ' || *p == '\r') p++;
        if(*p) return;

        furi_mutex_acquire(app->mutex, FuriWaitForever);
        if(strcmp(app->quota.provider, tag) != 0) {
            strncpy(app->quota.provider, tag, sizeof(app->quota.provider) - 1);
            app->quota.provider[sizeof(app->quota.provider) - 1] = '\0';
            app->quota.has_data = false;
        }
        furi_mutex_release(app->mutex);

        app->host_synced = true;
        app->api_error = true;
        app->waiting_reply = false;
        return;
    }

    if(strncmp(line, "DATA ", 5) != 0) {
        return;
    }

    const char* p = line + 5;
    char tag[12];
    if(!dnu_read_tag(&p, tag, sizeof(tag))) return;

    long values[6];
    for(int i = 0; i < 6; i++) {
        char* end = NULL;
        values[i] = strtol(p, &end, 10);
        if(end == p) return;
        p = end;
    }
    while(*p == ' ' || *p == '\r') p++;
    if(*p) return;

    if(values[0] < -1 || values[0] > 100 || values[3] < -1 || values[3] > 100) {
        return;
    }

    furi_mutex_acquire(app->mutex, FuriWaitForever);
    strncpy(app->quota.provider, tag, sizeof(app->quota.provider) - 1);
    app->quota.provider[sizeof(app->quota.provider) - 1] = '\0';
    app->quota.primary_used = (int16_t)values[0];
    app->quota.primary_no_reset = (values[1] < 0);
    app->quota.primary_reset_s =
        app->quota.primary_no_reset ? 0 : dnu_clamp_u32(values[1], 2592000);
    app->quota.primary_mins = dnu_clamp_u32(values[2], 43200);
    app->quota.secondary_used = (int16_t)values[3];
    app->quota.secondary_no_reset = (values[4] < 0);
    app->quota.secondary_reset_s =
        app->quota.secondary_no_reset ? 0 : dnu_clamp_u32(values[4], 2592000);
    app->quota.secondary_mins = dnu_clamp_u32(values[5], 43200);
    app->quota.received_tick = furi_get_tick();
    app->quota.has_data = true;
    furi_mutex_release(app->mutex);

    app->host_synced = true;
    app->api_error = false;
    app->waiting_reply = false;
}

/* Executes inside the BLE thread: never call ble_profile_serial_tx() here. */
static uint16_t dnu_ble_rx_callback(SerialServiceEvent event, void* context) {
    DnuMonitorApp* app = context;
    if(event.event != SerialServiceEventTypeDataReceived) return 0;

    for(uint16_t i = 0; i < event.data.size; i++) {
        char ch = (char)event.data.buffer[i];
        if(ch == '\r') continue;

        if(ch == '\n') {
            app->rx_buf[app->rx_len] = '\0';
            if(app->rx_len > 0 && !app->rx_overflow) {
                dnu_parse_line(app, app->rx_buf);
                view_port_update(app->view_port);
            }
            app->rx_len = 0;
            app->rx_overflow = false;
        } else if(app->rx_len < DNU_RX_BUF_SIZE - 1) {
            app->rx_buf[app->rx_len++] = ch;
        } else {
            app->rx_overflow = true;
        }
    }

    return DNU_RX_BUF_SIZE;
}

static void dnu_bt_status_callback(BtStatus status, void* context) {
    DnuMonitorApp* app = context;
    bool is_connected = (status == BtStatusConnected);

    if(is_connected && app->ble_profile) {
        ble_profile_serial_set_event_callback(
            app->ble_profile, DNU_RX_BUF_SIZE, dnu_ble_rx_callback, app);
        ble_profile_serial_set_rpc_active(app->ble_profile, false);
        app->rx_len = 0;
        app->rx_overflow = false;
        app->connect_tick = furi_get_tick();
        app->reclaim_serial = true;
        app->hello_pending = true;
    } else {
        app->reclaim_serial = false;
        app->hello_pending = false;
    }

    app->host_synced = false;
    app->waiting_reply = false;
    app->connected = is_connected;
    view_port_update(app->view_port);
}

static void dnu_ble_start(DnuMonitorApp* app) {
    app->bt = furi_record_open(RECORD_BT);
    bt_disconnect(app->bt);
    furi_delay_ms(200);

    app->ble_profile = bt_profile_start(app->bt, ble_profile_serial, NULL);
    if(!app->ble_profile) {
        FURI_LOG_E(DNU_TAG, "Failed to start BLE serial profile");
        return;
    }

    ble_profile_serial_set_event_callback(
        app->ble_profile, DNU_RX_BUF_SIZE, dnu_ble_rx_callback, app);
    ble_profile_serial_set_rpc_active(app->ble_profile, false);
    furi_hal_bt_start_advertising();
    bt_set_status_changed_callback(app->bt, dnu_bt_status_callback, app);
    app->ble_ready = true;
}

static void dnu_ble_stop(DnuMonitorApp* app) {
    if(app->ble_profile) {
        bt_set_status_changed_callback(app->bt, NULL, NULL);
        bt_disconnect(app->bt);
        furi_delay_ms(200);
        bt_profile_restore_default(app->bt);
        app->ble_profile = NULL;
    }
    furi_record_close(RECORD_BT);
}

static void dnu_format_countdown(char* out, size_t size, uint32_t seconds) {
    uint32_t mins = seconds / 60;
    if(mins >= 24 * 60) {
        snprintf(out, size, "%lud %luh", (unsigned long)(mins / 1440), (unsigned long)((mins % 1440) / 60));
    } else if(mins >= 60) {
        snprintf(out, size, "%luh %02lum", (unsigned long)(mins / 60), (unsigned long)(mins % 60));
    } else if(mins > 0) {
        snprintf(out, size, "%lum", (unsigned long)mins);
    } else {
        snprintf(out, size, "now");
    }
}

static void dnu_format_span(char* out, size_t size, uint32_t minutes, const char* fallback) {
    if(minutes == 0) {
        snprintf(out, size, "%s", fallback);
    } else if(minutes % 1440 == 0) {
        snprintf(out, size, "%lud", (unsigned long)(minutes / 1440));
    } else if(minutes % 60 == 0) {
        snprintf(out, size, "%luh", (unsigned long)(minutes / 60));
    } else {
        snprintf(out, size, "%lum", (unsigned long)minutes);
    }
}

static void dnu_draw_window(
    Canvas* canvas,
    int y,
    const char* label,
    int used_pct,
    uint32_t reset_s,
    bool show_remaining,
    bool expired,
    bool no_reset) {
    char buf[24];
    canvas_set_font(canvas, FontSecondary);
    canvas_draw_str(canvas, 3, y, label);

    if(used_pct < 0) {
        canvas_draw_str_aligned(canvas, 124, y, AlignRight, AlignBottom, "unavailable");
        canvas_draw_rframe(canvas, 3, y + 3, 121, 7, 2);
        return;
    }

    if(no_reset) {
        snprintf(buf, sizeof(buf), "ready");
    } else if(expired) {
        snprintf(buf, sizeof(buf), "syncing");
    } else {
        dnu_format_countdown(buf, sizeof(buf), reset_s);
    }
    canvas_draw_str_aligned(canvas, 89, y, AlignRight, AlignBottom, buf);

    int display_pct = show_remaining ? (100 - used_pct) : used_pct;
    snprintf(buf, sizeof(buf), "%d%%", display_pct);
    canvas_set_font(canvas, FontPrimary);
    canvas_draw_str_aligned(canvas, 125, y + 1, AlignRight, AlignBottom, buf);

    canvas_draw_rframe(canvas, 3, y + 3, 121, 7, 2);
    int fill_w = (117 * display_pct) / 100;
    if(fill_w > 0) {
        canvas_draw_box(canvas, 5, y + 5, fill_w, 3);
    }

    canvas_set_color(canvas, ColorWhite);
    for(int i = 1; i < 4; i++) {
        int tick_x = 3 + (121 * i) / 4;
        canvas_draw_line(canvas, tick_x, y + 5, tick_x, y + 7);
    }
    canvas_set_color(canvas, ColorBlack);
}

static void dnu_render_callback(Canvas* canvas, void* context) {
    DnuMonitorApp* app = context;
    canvas_clear(canvas);

    uint32_t freq = furi_kernel_get_tick_frequency();
    if(furi_get_tick() - app->started_tick < (1800 * freq) / 1000) {
        canvas_set_font(canvas, FontSecondary);
        canvas_draw_str_aligned(canvas, 64, 18, AlignCenter, AlignBottom, "DefinetlyNot");
        canvas_set_font(canvas, FontPrimary);
        canvas_draw_str_aligned(canvas, 64, 35, AlignCenter, AlignBottom, "USAGE MONITOR");
        canvas_draw_line(canvas, 28, 42, 100, 42);
        canvas_set_font(canvas, FontSecondary);
        canvas_draw_str_aligned(canvas, 64, 56, AlignCenter, AlignBottom, "BLE · DNU 1");
        return;
    }

    furi_mutex_acquire(app->mutex, FuriWaitForever);
    DnuQuotaState q = app->quota;
    furi_mutex_release(app->mutex);

    const char* title = q.provider[0] ? q.provider : "CODEX";
    uint32_t age_s = q.has_data ? (furi_get_tick() - q.received_tick) / freq : 0;

    canvas_draw_rbox(canvas, 0, 0, 128, 13, 2);
    canvas_set_color(canvas, ColorWhite);
    canvas_set_font(canvas, FontPrimary);
    canvas_draw_str(canvas, 4, 10, title);

    canvas_set_font(canvas, FontSecondary);
    const char* status = app->api_error    ? "API ERR" :
                         app->waiting_reply ? "SYNC..." :
                         !app->ble_ready    ? "BT ERR" :
                         !app->connected    ? "OFFLINE" :
                         !q.has_data        ? "LINKED" :
                         age_s > 150        ? "STALE" :
                                              "LIVE";
    canvas_draw_str_aligned(canvas, 124, 10, AlignRight, AlignBottom, status);
    canvas_set_color(canvas, ColorBlack);

    if(!q.has_data) {
        canvas_set_font(canvas, FontPrimary);
        canvas_draw_str_aligned(
            canvas,
            64,
            30,
            AlignCenter,
            AlignCenter,
            app->api_error ? "Check CLI login" : "Waiting for PC");
        canvas_set_font(canvas, FontSecondary);
        canvas_draw_str_aligned(
            canvas, 64, 43, AlignCenter, AlignCenter, "DefinetlyNotUsageMonitor");
    } else {
        char span[12];
        uint32_t r1 = q.primary_reset_s > age_s ? q.primary_reset_s - age_s : 0;
        uint32_t r2 = q.secondary_reset_s > age_s ? q.secondary_reset_s - age_s : 0;

        dnu_format_span(span, sizeof(span), q.primary_mins, "Win 1");
        dnu_draw_window(
            canvas, 25, span, q.primary_used, r1, app->show_remaining, r1 == 0, q.primary_no_reset);

        dnu_format_span(span, sizeof(span), q.secondary_mins, "Win 2");
        dnu_draw_window(
            canvas, 46, span, q.secondary_used, r2, app->show_remaining, r2 == 0, q.secondary_no_reset);
    }

    canvas_set_font(canvas, FontSecondary);
    canvas_draw_str(canvas, 3, 63, "OK sync");
    canvas_draw_str_aligned(canvas, 64, 63, AlignCenter, AlignBottom, "^v src");
    canvas_draw_str_aligned(
        canvas, 125, 63, AlignRight, AlignBottom, app->show_remaining ? "<> LEFT" : "<> USED");
}

static void dnu_input_callback(InputEvent* event, void* context) {
    DnuMonitorApp* app = context;
    furi_message_queue_put(app->input_queue, event, 0);
}

int32_t dnu_monitor_app(void* p) {
    UNUSED(p);

    DnuMonitorApp* app = malloc(sizeof(DnuMonitorApp));
    memset(app, 0, sizeof(DnuMonitorApp));
    app->started_tick = furi_get_tick();
    app->show_remaining = true;
    strcpy(app->quota.provider, "CODEX");

    app->notifications = furi_record_open(RECORD_NOTIFICATION);
    notification_message_block(app->notifications, &dnu_idle_floor_seq);
    notification_message(app->notifications, &sequence_display_backlight_on);

    app->mutex = furi_mutex_alloc(FuriMutexTypeNormal);
    app->input_queue = furi_message_queue_alloc(8, sizeof(InputEvent));
    app->view_port = view_port_alloc();
    view_port_draw_callback_set(app->view_port, dnu_render_callback, app);
    view_port_input_callback_set(app->view_port, dnu_input_callback, app);

    app->gui = furi_record_open(RECORD_GUI);
    gui_add_view_port(app->gui, app->view_port, GuiLayerFullscreen);

    dnu_ble_start(app);

    uint32_t freq = furi_kernel_get_tick_frequency();
    InputEvent event;

    while(true) {
        uint32_t wait_ms =
            (app->connected && (!app->host_synced || app->hello_pending || app->reclaim_serial))
                ? 250
                : 1000;

        if(furi_message_queue_get(app->input_queue, &event, wait_ms) == FuriStatusOk) {
            if(event.key == InputKeyBack && event.type == InputTypeShort) {
                break;
            }

            if((event.key == InputKeyLeft || event.key == InputKeyRight) &&
               event.type == InputTypeShort) {
                app->show_remaining = !app->show_remaining;
            }

            if(event.key == InputKeyOk && event.type == InputTypeShort && app->connected &&
               app->ble_profile) {
                app->waiting_reply = true;
                app->sync_tick = furi_get_tick();
                ble_profile_serial_tx(
                    app->ble_profile, (uint8_t*)DNU_SYNC_LINE, strlen(DNU_SYNC_LINE));
            }

            if((event.key == InputKeyUp || event.key == InputKeyDown) &&
               event.type == InputTypeShort && app->connected && app->ble_profile) {
                const char* cmd = (event.key == InputKeyDown) ? DNU_NEXT_LINE : DNU_PREV_LINE;
                app->waiting_reply = true;
                app->sync_tick = furi_get_tick();
                ble_profile_serial_tx(app->ble_profile, (uint8_t*)cmd, strlen(cmd));
            }
        }

        if(app->reclaim_serial && app->connected && app->ble_profile &&
           furi_get_tick() - app->connect_tick >= (250 * freq) / 1000) {
            ble_profile_serial_set_event_callback(
                app->ble_profile, DNU_RX_BUF_SIZE, dnu_ble_rx_callback, app);
            ble_profile_serial_set_rpc_active(app->ble_profile, false);
            app->reclaim_serial = false;
        }

        if(app->connected && app->ble_profile && (!app->host_synced || app->hello_pending)) {
            app->hello_pending = false;
            ble_profile_serial_tx(
                app->ble_profile, (uint8_t*)DNU_HELLO_LINE, strlen(DNU_HELLO_LINE));
        }

        if(app->waiting_reply && furi_get_tick() - app->sync_tick > 15 * freq) {
            app->waiting_reply = false;
        }

        view_port_update(app->view_port);
    }

    dnu_ble_stop(app);
    gui_remove_view_port(app->gui, app->view_port);
    furi_record_close(RECORD_GUI);
    view_port_free(app->view_port);
    furi_message_queue_free(app->input_queue);
    furi_mutex_free(app->mutex);

    notification_message_block(app->notifications, &sequence_display_backlight_enforce_auto);
    notification_message_block(app->notifications, &sequence_display_backlight_on);
    furi_record_close(RECORD_NOTIFICATION);

    free(app);
    return 0;
}
