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
	private const double GreenSeconds = 5.0;
	private const double AllRedSeconds = 1.0;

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

	private readonly DriverTrafficIndex _trafficIndex;
	private readonly List<Driver> _nearbyDrivers = new();
	private Driver _exclusiveCrossing;
	private bool _verticalGreen = true;
	private double _phaseSeconds;
	private bool _allRed;

	private JunctionController(Vector2I cell, Vector2 center, float stopDistance, SignalSettings settings,
		DriverTrafficIndex trafficIndex)
	{
		Cell = cell;
		Center = center;
		StopDistance = stopDistance;
		Settings = settings;
		_trafficIndex = trafficIndex;
	}

	// builds a controller for signal types that are implemented, otherwise null (no signal)
	internal static JunctionController Create(Vector2I cell, Vector2 center, float stopDistance, SignalSettings settings,
		DriverTrafficIndex trafficIndex) =>
		settings.Type == SignalType.None ? null :
			new JunctionController(cell, center, stopDistance, settings, trafficIndex);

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
		if (_exclusiveCrossing == driver) _exclusiveCrossing = null;
	}

	// the driver left the sim (arrived or reset), wherever it was
	public void Forget(Driver driver)
	{
		Exit(driver);
		_queue.Remove(driver);
		_stoppedFor.Remove(driver);
	}

	public bool IsGreen(Vector2 approach) => !_allRed && (approach.Y != 0) == _verticalGreen;

	public bool Update(double delta)
	{
		if (Settings.Type != SignalType.TrafficLight) return false;
		_phaseSeconds += delta;
		if (_allRed)
		{
			// let cars already inside finish crossing before the next green light
			if (_phaseSeconds < AllRedSeconds || _inside.Count > 0) return false;
			_verticalGreen = !_verticalGreen;
		}
		else if (_phaseSeconds < GreenSeconds)
		{
			return false;
		}

		_allRed = !_allRed;
		_phaseSeconds = 0;
		return true;
	}

	internal Vector2 GetApproach(Vector2 position)
	{
		Vector2 offset = position - Center;
		return Mathf.Abs(offset.X) >= Mathf.Abs(offset.Y)
			? new Vector2(Mathf.Sign(offset.X), 0)
			: new Vector2(0, Mathf.Sign(offset.Y));
	}

	internal bool RequestTrafficLight(Driver driver, Vector2 approach, Vector2 exit, bool atLine, double delta)
	{
		if (_allRed || _exclusiveCrossing != null) return false;

		float turn = approach.Cross(exit);
		if (IsGreen(approach))
		{
			// give left turns the intersection to themselves
			if (turn > 0.0f)
			{
				if (_inside.Count > 0) return false;
				_exclusiveCrossing = driver;
			}
		}
		else
		{
			if (turn >= 0.0f || !atLine || !WaitedAtLine(driver, delta)) return false;
			if (_inside.Count > 0 || IncomingCarOnAxis(driver, _verticalGreen)) return false;
			_exclusiveCrossing = driver;
		}

		_stoppedFor.Remove(driver);
		_inside.Add(driver);
		return true;
	}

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
		if (_inside.Count > 0 || _queue[0] != driver || IncomingCarOnAxis(driver, Settings.MajorIsVertical)) return false;

		_queue.RemoveAt(0);
		_inside.Add(driver);
		_sideInside.Add(driver);
		return true;
	}

	// a full stop at the line, then the driver joins the line of cars waiting their turn
	private bool FinishedStopping(Driver driver, double delta)
	{
		if (_queue.Contains(driver)) return true;

		if (!WaitedAtLine(driver, delta)) return false;

		_stoppedFor.Remove(driver);
		_queue.Add(driver);
		return true;
	}

	private bool WaitedAtLine(Driver driver, double delta)
	{
		double stopped = _stoppedFor.GetValueOrDefault(driver);
		if (stopped >= StopSeconds) return true;
		stopped += delta;
		_stoppedFor[driver] = stopped;
		return stopped >= StopSeconds;
	}

	// which road a position is on, judged by which axis it is further out along
	private bool IsOnMainRoad(Vector2 position)
	{
		Vector2 fromCenter = position - Center;
		bool vertical = Mathf.Abs(fromCenter.Y) > Mathf.Abs(fromCenter.X);
		return vertical == Settings.MajorIsVertical;
	}

	// checks for approaching traffic on the road with priority
	private bool IncomingCarOnAxis(Driver waiting, bool vertical)
	{
		Vector2 mainAxis = vertical ? Vector2.Down : Vector2.Right;
		Vector2 sideAxis = vertical ? Vector2.Right : Vector2.Down;

		_trafficIndex.CollectNearby(Center, GapDistance, _nearbyDrivers);
		foreach (Driver other in _nearbyDrivers)
		{
			if (other == waiting || !other.IsMoving || _inside.Contains(other)) continue;

			Vector2 toCenter = Center - other.GlobalPosition;
			float along = Mathf.Abs(toCenter.Dot(mainAxis));
			float across = Mathf.Abs(toCenter.Dot(sideAxis));

			// on the main road itself, within the gap, and facing the junction
			if (across > StopDistance * 0.6f || along > GapDistance) continue;
			if (!other.IsHeadingToward(Center)) continue;

			return true;
		}

		return false;
	}
}
