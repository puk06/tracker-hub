// C ABI shim around HTC's VIVE Ultimate Tracker SDK.
//
// The SDK exposes a C++ virtual interface (vive::ITrackerSubscriber) that C#
// cannot implement directly. This small shim implements the subscriber and
// forwards every callback to function pointers supplied by the managed
// TrackerHub.Vut backend. It contains no policy of its own.

#include "ultimate_tracker.h"

#include <cstddef>
#include <cstdint>
#include <cstring>

namespace
{

struct th_tracker_data
{
	float location[3];
	float rotation[4];
	float velocity[3];
	float angular_velocity[3];
	int64_t timestamp_us;
	uint32_t id;
	uint32_t flags;
	uint8_t state;
	uint8_t button;
	uint8_t clicks;
	uint8_t battery;
};

static_assert(sizeof(th_tracker_data) == 80, "layout must match the C# side");
static_assert(offsetof(th_tracker_data, timestamp_us) == 56, "timestamp offset");
static_assert(offsetof(th_tracker_data, id) == 64, "id offset");
static_assert(offsetof(th_tracker_data, state) == 72, "state offset");

constexpr uint32_t max_reported_states = 64;

struct th_callbacks
{
	void * user;
	void (*server_start)(void *);
	void (*server_stop)(void *);
	void (*add)(void *, uint32_t, const char *);
	void (*update)(void *, const th_tracker_data *);
	void (*click)(void *, uint32_t, int, int);
	void (*remove)(void *, uint32_t);
	void (*command_response)(void *, const char *, const char *, const uint8_t *, uint32_t);
};

th_callbacks g_callbacks{};
class Subscriber * g_subscriber = nullptr;

class Subscriber final : public vive::ITrackerSubscriber
{
public:
	void ServerStart() override
	{
		if (g_callbacks.server_start)
			g_callbacks.server_start(g_callbacks.user);
	}

	void ServerStop() override
	{
		if (g_callbacks.server_stop)
			g_callbacks.server_stop(g_callbacks.user);
	}

	void Add(uint32_t tracker_id, char const * name) override
	{
		if (g_callbacks.add)
			g_callbacks.add(g_callbacks.user, tracker_id, name ? name : "");
	}

	void Update(const vive::TrackerData & data) override
	{
		if (not g_callbacks.update)
			return;

		th_tracker_data out{};
		std::memcpy(out.location, data.Location, sizeof(out.location));
		std::memcpy(out.rotation, data.Rotation, sizeof(out.rotation));
		std::memcpy(out.velocity, data.Velocity, sizeof(out.velocity));
		std::memcpy(out.angular_velocity, data.AngularVelocity, sizeof(out.angular_velocity));
		out.timestamp_us = data.Timestamp_us;
		out.id = data.Id;
		out.flags = data.Flags;
		out.state = static_cast<uint8_t>(data.State);
		out.button = data.Button;
		out.clicks = data.Clicks;
		out.battery = data.Battery;
		g_callbacks.update(g_callbacks.user, &out);
	}

	void Click(uint32_t tracker_id, int button_id, int clicks) override
	{
		if (g_callbacks.click)
			g_callbacks.click(g_callbacks.user, tracker_id, button_id, clicks);
	}

	void Remove(uint32_t tracker_id) override
	{
		if (g_callbacks.remove)
			g_callbacks.remove(g_callbacks.user, tracker_id);
	}

	void CommandResponse(const vive::TrackerCommandResponse & response) override
	{
		if (not g_callbacks.command_response)
			return;

		uint8_t states[max_reported_states]{};
		const uint32_t count = response.TrackerStates ? (response.NumTrackers < max_reported_states ? response.NumTrackers : max_reported_states) : 0;
		for (uint32_t i = 0; i < count; ++i)
			states[i] = static_cast<uint8_t>(response.TrackerStates[i]);

		g_callbacks.command_response(
		        g_callbacks.user,
		        response.Command ? response.Command : "",
		        response.Result ? response.Result : "",
		        count > 0 ? states : nullptr,
		        count);
	}
};

} // namespace

extern "C"
{

int th_start(const th_callbacks * callbacks)
{
	if (g_subscriber or callbacks == nullptr)
		return 0;

	g_callbacks = *callbacks;
	g_subscriber = new Subscriber();
	if (not vive::StartTrackerServer())
	{
		delete g_subscriber;
		g_subscriber = nullptr;
		return -1;
	}

	return 0;
}

void th_stop()
{
	if (g_subscriber == nullptr)
		return;

	vive::StopTrackerServer();
	delete g_subscriber;
	g_subscriber = nullptr;
}

int th_send_command(const char * command)
{
	if (g_subscriber == nullptr or command == nullptr)
		return 0;

	return g_subscriber->SendCommand(command) ? 1 : 0;
}

int64_t th_get_timestamp()
{
	return vive::GetTimestamp();
}

uint32_t th_get_num_trackers()
{
	return vive::GetNumTrackers();
}

const char * th_get_version()
{
	return vive::GetVersion();
}

}
