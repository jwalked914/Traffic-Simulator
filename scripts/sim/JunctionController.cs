using Godot;
using System.Collections.Generic;

// runtime traffic control for one signaled intersection, created when the sim starts
// drivers call RequestEntry every frame while they wait at the stop line
// each signal type's rules live in its own section below, picked by Settings.Type
public class JunctionController
{
	public const double StopSeconds = 0.5;
	// two-way stop: a side-road car only goes if no main-road car is closer than this
	public const float GapDistance = 150.0f;

	public Vector2I Cell { get; }
	public Vector2 Center { get; }       // global position of the junction center
	public float StopDistance { get; }   // how far from the center cars wait
	public SignalSettings Settings { get; }

	// drivers currently driving through the junction
	private readonly HashSet<Driver> _inside = new();

	// stop signs: how long each car has been stopped, and the line of cars done stopping
	private readonly Dictionary<Driver, double> _stoppedFor = new();
	private readonly List<Driver> _queue = new();

	// two-way stop: side-road cars driving through right now (main-road cars wait for them)
	private readonly HashSet<Driver> _sideInside = new();

	// every car in the sim, for spotting main-road traffic coming toward the junction
	private readonly IEnumerable<Driver> _drivers;

	private JunctionController(Vector2I cell, Vector2 center, float stopDistance, SignalSettings settings,
		IEnumerable<Driver> drivers)
	{
		Cell = cell;
		Center = center;
		StopDistance = stopDistance;
		Settings = settings;
		_drivers = drivers;
	}

	// builds a controller for signal types that are implemented, otherwise null (no signal)
	public static JunctionController Create(Vector2I cell, Vector2 center, float stopDistance, SignalSettings settings,
		IEnumerable<Driver> drivers) =>
		settings.Type switch
		{
			SignalType.AllWayStop or SignalType.TwoWayStop =>
				new JunctionController(cell, center, stopDistance, settings, drivers),
			_ => null // traffic lights are not built yet
		};

	// called every frame by a driver waiting at the stop line; true means it may go
	public bool RequestEntry(Driver driver, double delta) => Settings.Type switch
	{
		SignalType.AllWayStop => RequestAllWayStop(driver, delta),
		SignalType.TwoWayStop => RequestTwoWayStop(driver, delta),
		_ => true
	};

	// the driver has cleared the junction
	public void Exit(Driver driver)
	{
		_inside.Remove(driver);
		_sideInside.Remove(driver);
	}

	// the driver left the sim (arrived or reset), wherever it was
	public void Forget(Driver driver)
	{
		_inside.Remove(driver);
		_sideInside.Remove(driver);
		_queue.Remove(driver);
		_stoppedFor.Remove(driver);
	}

	// for timed signals like traffic lights
	public void Update(double delta) { }

	// all-way stop: every car stops, then they go one at a time
	// in the order they finished stopping
	private bool RequestAllWayStop(Driver driver, double delta)
	{
		if (!FinishedStopping(driver, delta)) return false;

		// then wait until the junction is empty and it's this driver's turn
		if (_inside.Count > 0 || _queue[0] != driver) return false;

		_queue.RemoveAt(0);
		_inside.Add(driver);
		return true;
	}

	// two-way stop: the main road drives through; side roads stop, then wait for a gap
	private bool RequestTwoWayStop(Driver driver, double delta)
	{
		if (IsOnMainRoad(driver.GlobalPosition))
		{
			// main road only waits for a side-road car that is already crossing
			if (_sideInside.Count > 0) return false;

			_inside.Add(driver);
			return true;
		}

		if (!FinishedStopping(driver, delta)) return false;

		// one side-road car at a time, in order, and only into an empty junction with a gap
		if (_inside.Count > 0 || _queue[0] != driver || MainRoadCarComing(driver)) return false;

		_queue.RemoveAt(0);
		_inside.Add(driver);
		_sideInside.Add(driver);
		return true;
	}

	// a full stop at the line, then the driver joins the line of cars waiting their turn
	private bool FinishedStopping(Driver driver, double delta)
	{
		if (_queue.Contains(driver)) return true;

		double stopped = _stoppedFor.GetValueOrDefault(driver) + delta;
		_stoppedFor[driver] = stopped;
		if (stopped < StopSeconds) return false;

		_stoppedFor.Remove(driver);
		_queue.Add(driver);
		return true;
	}

	// which road a position is on, judged by which axis it is further out along
	private bool IsOnMainRoad(Vector2 position)
	{
		Vector2 fromCenter = position - Center;
		bool vertical = Mathf.Abs(fromCenter.Y) > Mathf.Abs(fromCenter.X);
		return vertical == Settings.MajorIsVertical;
	}

	// true if a main-road car is close and heading into the junction
	private bool MainRoadCarComing(Driver waiting)
	{
		Vector2 mainAxis = Settings.MajorIsVertical ? Vector2.Down : Vector2.Right;
		Vector2 sideAxis = Settings.MajorIsVertical ? Vector2.Right : Vector2.Down;

		foreach (Driver other in _drivers)
		{
			if (other == waiting || !other.IsMoving || _inside.Contains(other)) continue;

			Vector2 toCenter = Center - other.GlobalPosition;
			float along = Mathf.Abs(toCenter.Dot(mainAxis));
			float across = Mathf.Abs(toCenter.Dot(sideAxis));

			// on the main road itself, within the gap, and facing the junction
			if (across > StopDistance * 0.6f || along > GapDistance) continue;
			if (Vector2.FromAngle(other.Rotation).Dot(toCenter) <= 0) continue;

			return true;
		}

		return false;
	}
}
