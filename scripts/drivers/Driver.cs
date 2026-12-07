
using Godot;
using System;
using System.Collections.Generic;

public enum DriverPersonality
{
    Passive,
    Normal,
    Aggressive
}

public partial class Driver : Node2D
{
    //driver id
    public int DriverId { get; set; }
    //driver personality
    public DriverPersonality Personality { get; set; } = DriverPersonality.Normal;

    //drivers speed
    public float Speed { get; private set; }

    public double TravelTimeSeconds { get; private set; }
    public double IdealTravelTimeSeconds { get; private set; }
    public double CongestionTimeSeconds { get; private set; }
    public double ControlWaitTimeSeconds { get; private set; }
    public double OverlapTimeSeconds { get; private set; }
    public int OverlapEventCount { get; private set; }

    //start and destination
    // assigned by the producer's route to a consumer
    public LaneID? SourceLane { get; set; }
    public LaneID? DestinationLane { get; set; }
    public event Action<Driver> Arrived;
    private Vector2 _sourceOpening;
    private Vector2 _sourceDirection;
    private bool _hasTunnelOpenings;
    private bool _hasLeftTunnel;
    private bool _enteringTunnel;
    private float _speedOffsetMph;

    private float GetSpeedForLimit(float speedLimit)
    {
        return Mathf.Max(1.0f, speedLimit + _speedOffsetMph) * (120.0f / 35.0f);
    }

    //calculate how long a rouet should take for travel time stats
    private double CalculateIdealTravelTime (IReadOnlyList<Vector2> points, IReadOnlyList<float> speedLimits, bool reversingSegment = false)
    {
        double totalTime = 0;

        for (int i = 1; i < points.Count; i++)
        {
            float distance = points[i-1].DistanceTo(points[i]);
            float speed = GetSpeedForLimit(speedLimits[i]);

            if (reversingSegment && i == 1)
            {
                speed *= 0.5f;
            }

            if (speed > 0)
            {
                totalTime += distance / speed;
            }
        }
        return totalTime;
    }

    //car graphics
    //colors for spawned cars
    private static readonly Color[] AvailableCarColors =
    {
        new Color("#E53935"), // Red
        new Color("#FB8C00"), // Orange
        new Color("#FDD835"), // Yellow
        new Color("#43A047"), // Green
        new Color("#1E88E5"), // Blue
        new Color("#8E44AD")  // Purple
    };

    //random number generated to choose random color for car
    private static readonly RandomNumberGenerator Random =
    CreateRandomGenerator();

    private static RandomNumberGenerator CreateRandomGenerator()
    {
        var random = new RandomNumberGenerator();
        random.Randomize();
        return random;
    }

    //default for now
    public Color CarColor { get; private set; } = Colors.White;

    //assigns random car color, has to be called right now
    public void AssignRandomCarColor()
    {
        int colorIndex = Random.RandiRange(
            0,
            AvailableCarColors.Length - 1
        );

        CarColor = AvailableCarColors[colorIndex];

        UpdateCarAppearance();
    }

    private CarVisual _carGraphics;

    public CarVisual CarGraphics
    {
        get => _carGraphics;
        set
        {
            _carGraphics = value;
            UpdateCarAppearance();
        }
    }

    public override void _Ready()
    {
        // keep the same offset when the driver changes roads
        _speedOffsetMph = Personality switch
        {
            DriverPersonality.Passive => -Random.RandfRange(5.0f, 10.0f),
            DriverPersonality.Aggressive => Random.RandfRange(5.0f, 10.0f),
            _ => 0.0f
        };
        Speed = GetSpeedForLimit(35.0f);

        // choose color for car
        AssignRandomCarColor();

        // Create car visual
        CarGraphics = new CarVisual();
        CarGraphics.Name = "CarVisual";
        AddChild(CarGraphics);
    }


    //path the driver will travel through
    public List<LaneID> Route { get; private set; } = new List<LaneID>();

    
    // world coordinates
    private readonly List<Vector2> _waypoints = new List<Vector2>();
    //speed limit for each waypoint
    private readonly List<float> _waypointSpeedLimits = new List<float>();

    // The next waypoint the driver is going to
    private int _currentWaypoint = 0;
    internal int NextWaypoint => _currentWaypoint;
    internal int WaypointCount => _waypoints.Count;
    private bool _backOut;
    private int _parkingDrivewayWaypoint = -1;
    // keep driveway priority through the turn back onto the road
    private bool InParkingDriveway => _parkingDrivewayWaypoint >= 0 &&
        _currentWaypoint >= _parkingDrivewayWaypoint - 1 &&
        _currentWaypoint <= _parkingDrivewayWaypoint + (_backOut ? 1 : 0);
    private Structure _parkingDestination;
    private int _parkingApproachStart;
    private int _parkingQueueWaypoint;

    internal bool IsHeadingToward(Vector2 point)
    {
        if (!IsMoving || _currentWaypoint >= _waypoints.Count) return false;
        Vector2 position = GlobalPosition;
        return (_waypoints[_currentWaypoint] - position).Dot(point - position) > 0.0f;
    }

    private DriverTrafficIndex _trafficIndex;
    private readonly List<Driver> _nearbyDrivers = new();

    private const float SafeFollowDistance = 32.0f;
    private const float DetectionDistance = 70.0f;
    private const float AggressiveFollowRange = 48.0f;
    private const float LaneDetectionWidth = 10.0f;

    //distance for cars crossing directions
    private const float IntersectionConflictDistance = 36.0f;

    private const float CarHalfLength = 15.0f;
    private const float CarHalfWidth = 7.0f;
    private const float OverlapRangeSquared = 4 * (CarHalfLength * CarHalfLength + CarHalfWidth * CarHalfWidth);
    private static readonly float OverlapRange = Mathf.Sqrt(OverlapRangeSquared);

    private readonly HashSet<int> _overlappingDrivers = new();
    private readonly HashSet <int> _overlappingDriversThisFrame = new();


    internal void SetTrafficIndex(DriverTrafficIndex trafficIndex)
    {
        _trafficIndex = trafficIndex;
        _trafficIndex.Add(this);
    }

    private void MoveTo(Vector2 position)
    {
        Vector2 previous = GlobalPosition;
        if (previous == position) return;
        GlobalPosition = position;
        _trafficIndex?.Move(this, previous, position);
    }

    //signaled intersections in this run
    private IReadOnlyCollection<JunctionController> _junctions;
    //the signaled junction the driver is driving through, and the one it's waiting at
    private JunctionController _insideJunction;
    private JunctionController _waitingAt;

    //near a signaled junction, the signal decides who goes instead of the driver-id rule
    internal bool NearControlledJunction { get; private set; }

    public void SetJunctionControllers(IReadOnlyCollection<JunctionController> junctions)
    {
        _junctions = junctions;
    }

    // limits how far the driver can move at a junction
    private float HeldAtJunction(Vector2 direction, double delta, float travel)
    {
        NearControlledJunction = false;
        if (_junctions == null || _junctions.Count == 0) return travel;

        //driving through a junction: release it once past it and heading away
        if (_insideJunction != null)
        {
            Vector2 fromCenter = GlobalPosition - _insideJunction.Center;
            if (fromCenter.Length() > _insideJunction.StopDistance && fromCenter.Dot(direction) > 0)
            {
                _insideJunction.Exit(this);
                _insideJunction = null;
            }
            else
            {
                NearControlledJunction = true;
                return travel;
            }
        }

        foreach (JunctionController junction in _junctions)
        {
            Vector2 toCenter = junction.Center - GlobalPosition;
            float distance = toCenter.Length();
            float toLine = 0.0f;
            bool mayEnter;
            if (junction.Settings.Type == SignalType.TrafficLight)
            {
                if (distance > junction.StopDistance * 1.5f + travel) continue;
                Vector2 approach = junction.GetApproach(GlobalPosition);
                float towardLine = -direction.Dot(approach);
                if (towardLine <= 0.0f) continue;

                toLine = Mathf.Max(0.0f, (-toCenter.Dot(approach) - junction.StopDistance) / towardLine);
                Vector2 atLine = -toCenter + direction * toLine;
                if (Mathf.Abs(atLine.Cross(approach)) > junction.StopDistance) continue;

                NearControlledJunction = true;
                if (toLine > travel) continue;
                Vector2 exit = -approach;
                // look ahead to the next waypoint to determine where the vehicle is going
                if (_currentWaypoint + 1 < _waypoints.Count &&
                    _waypoints[_currentWaypoint].DistanceSquaredTo(junction.Center) < junction.StopDistance * junction.StopDistance)
                {
                    exit = junction.GetApproach(_waypoints[_currentWaypoint + 1]);
                }
                mayEnter = junction.RequestTrafficLight(this, approach, exit, toLine <= 0.01f, delta);
            }
            else
            {
                if (distance > junction.StopDistance * 1.5f) continue;
                NearControlledJunction = true;
                if (distance > junction.StopDistance || toCenter.Dot(direction) <= 0) continue;
                mayEnter = junction.RequestEntry(this, delta);
            }

            if (mayEnter)
            {
                _insideJunction = junction;
                _waitingAt = null;
                return travel;
            }

            _waitingAt = junction;
            return toLine;
        }

        _waitingAt = null;
        return travel;
    }

    //lets go of any junction when the driver leaves the road
    private void LeaveJunctionControl()
    {
        _insideJunction?.Forget(this);
        _waitingAt?.Forget(this);
        _insideJunction = null;
        _waitingAt = null;
        NearControlledJunction = false;
    }

    //checks whether another vehicle is ahead in the same lane
    //used to distinguish a normal wait from waiting congestion
    private bool HasVehicleAhead(Vector2 direction)
    {
        if (_trafficIndex == null)
            return false;

        Vector2 sideDirection = new Vector2(-direction.Y, direction.X);
        float followRange = Personality == DriverPersonality.Aggressive
            ? AggressiveFollowRange
            : DetectionDistance;

        Vector2 position = GlobalPosition;

        _trafficIndex.CollectNearby(
            position,
            followRange + LaneDetectionWidth,
            _nearbyDrivers
        );

        foreach (Driver other in _nearbyDrivers)
        {
            if (other == this || (!other.IsMoving && !other.IsWaitingInLane))
                continue;

            Vector2 difference = other.GlobalPosition - position;

            float distanceAhead = difference.Dot(direction);
            float sideDistance = Mathf.Abs(difference.Dot(sideDirection));

            if (distanceAhead > 0 &&
                distanceAhead < followRange &&
                sideDistance < LaneDetectionWidth)
            {
                return true;
            }
        }

        return false;
    }

    private float GetMovementSpeed(Vector2 direction)
    {
        float movementSpeed = Speed;
        if (_trafficIndex == null)
        {
            return movementSpeed;
        }

        Vector2 sideDirection = new Vector2(-direction.Y, direction.X);
        float followRange = Personality == DriverPersonality.Aggressive ? AggressiveFollowRange : DetectionDistance;
        Vector2 position = GlobalPosition;
        _trafficIndex.CollectNearby(position, followRange + LaneDetectionWidth, _nearbyDrivers);
        float maxDistanceSquared = followRange * followRange + LaneDetectionWidth * LaneDetectionWidth;
        bool inParkingDriveway = InParkingDriveway;
        bool onParkingApproach = _parkingDestination != null && _currentWaypoint >= _parkingApproachStart &&
            _currentWaypoint <= _parkingQueueWaypoint;
        float distanceToQueue = onParkingApproach ? GetDistanceToWaypoint(_parkingQueueWaypoint) : 0.0f;

        foreach (Driver other in _nearbyDrivers)
        {
            //prevent checking itself
            if (other == this || (!other.IsMoving && !other.IsWaitingInLane))
            {
                continue;
            }

            //cars waiting at the junction this driver is crossing never block it
            if (_insideJunction != null && other._waitingAt == _insideJunction)
            {
                continue;
            }

            Vector2 difference = other.GlobalPosition - position;
            float distanceSquared = difference.LengthSquared();
            if (distanceSquared > maxDistanceSquared) continue;

            if (_parkingDestination != null && _parkingDestination == other._parkingDestination &&
                _currentWaypoint >= _parkingApproachStart && other._currentWaypoint >= other._parkingApproachStart &&
                (onParkingApproach || other._currentWaypoint <= other._parkingQueueWaypoint))
            {
                // follow the queue around its corners instead of crossing through it
                if (onParkingApproach)
                {
                    float otherDistance = other._currentWaypoint <= other._parkingQueueWaypoint
                        ? other.GetDistanceToWaypoint(other._parkingQueueWaypoint)
                        : -other.GlobalPosition.DistanceTo(other._waypoints[other._parkingQueueWaypoint]);
                    float gap = distanceToQueue - otherDistance;
                    if (gap > 0.0f || (gap == 0.0f && DriverId > other.DriverId))
                    {
                        movementSpeed = Mathf.Min(movementSpeed, GetFollowingSpeed(gap, followRange));
                    }
                }
                continue;
            }

            //get other car direction
            Vector2 otherDirection = new Vector2(Mathf.Cos(other.Rotation), Mathf.Sin(other.Rotation));

            //check if traveling in different directions
            float directionDot = Mathf.Abs(direction.Dot(otherDirection));

            bool directionCross = directionDot < 0.866f;

            //handle cars in deadlock crossing (signaled junctions handle this themselves)
            if (other.IsMoving && directionCross && distanceSquared < IntersectionConflictDistance * IntersectionConflictDistance &&
                !NearControlledJunction && !other.NearControlledJunction)
            {
                // let cars already in the driveway clear it first
                bool getsPriority = inParkingDriveway != other.InParkingDriveway
                    ? inParkingDriveway
                    : DriverId < other.DriverId;
                if (getsPriority)
                {
                    continue;
                }
                else
                {
                    return 0.0f;
                }
            }

            // distance ahead of driver
            float distanceAhead = difference.Dot(direction);
            //distance between the lanes
            float sideDistance = Mathf.Abs(difference.Dot(sideDirection));

            // only check cars in same lane
            if (distanceAhead > 0 && distanceAhead < followRange && sideDistance < LaneDetectionWidth)
            {
                if (distanceAhead <= SafeFollowDistance)
                {
                    return 0.0f;
                }

                // slow down when approaching another car
                movementSpeed = Mathf.Min(movementSpeed, GetFollowingSpeed(distanceAhead, followRange));

            }
        }
        return movementSpeed;
    }

    private float GetFollowingSpeed(float gap, float followRange)
    {
        float factor = Mathf.Clamp((gap - SafeFollowDistance) / (followRange - SafeFollowDistance), 0.0f, 1.0f);
        return Speed * factor;
    }

    //overlap stats for collisions
    private void UpdateOverlapStatistics(double delta)
    {
        if (_trafficIndex == null)
            return;

        _overlappingDriversThisFrame.Clear();
        Vector2 position = GlobalPosition;
        _trafficIndex.CollectNearby(position, OverlapRange, _nearbyDrivers);

        foreach (Driver other in _nearbyDrivers)
        {
            
            if (other == this || other.DriverId <= DriverId)
                continue;


            if (!other.IsMoving && !other.IsWaitingInLane)
                continue;

            Vector2 difference = other.GlobalPosition - position;
            if (difference.LengthSquared() <= OverlapRangeSquared && AreVehiclesOverlapping(other, difference))
            {
                _overlappingDriversThisFrame.Add(other.DriverId);

                
                if (!_overlappingDrivers.Contains(other.DriverId))
                {
                    OverlapEventCount++;
                }
            }
        }

        OverlapTimeSeconds +=
            _overlappingDriversThisFrame.Count * delta;

        _overlappingDrivers.Clear();

        foreach (int driverId in _overlappingDriversThisFrame)
        {
            _overlappingDrivers.Add(driverId);
        }
    }

    private bool AreVehiclesOverlapping(Driver other, Vector2 difference)
    {
        Vector2 forwardA = new Vector2(
            Mathf.Cos(Rotation),
            Mathf.Sin(Rotation)
        );

        Vector2 sideA = new Vector2(-forwardA.Y, forwardA.X);

        Vector2 forwardB = new Vector2(
            Mathf.Cos(other.Rotation),
            Mathf.Sin(other.Rotation)
        );

        Vector2 sideB = new Vector2(-forwardB.Y, forwardB.X);

        return OverlapsOnAxis(difference, forwardA, forwardA, sideA, forwardB, sideB)
            && OverlapsOnAxis(difference, sideA, forwardA, sideA, forwardB, sideB)
            && OverlapsOnAxis(difference, forwardB, forwardA, sideA, forwardB, sideB)
            && OverlapsOnAxis(difference, sideB, forwardA, sideA, forwardB, sideB);
    }

    private static bool OverlapsOnAxis(
        Vector2 difference,
        Vector2 axis,
        Vector2 forwardA,
        Vector2 sideA,
        Vector2 forwardB,
        Vector2 sideB)
    {
        float radiusA =
            CarHalfLength * Mathf.Abs(forwardA.Dot(axis)) +
            CarHalfWidth * Mathf.Abs(sideA.Dot(axis));

        float radiusB =
            CarHalfLength * Mathf.Abs(forwardB.Dot(axis)) +
            CarHalfWidth * Mathf.Abs(sideB.Dot(axis));

        float distance = Mathf.Abs(difference.Dot(axis));

        return distance <= radiusA + radiusB;
    }

    // true when route to follow
    public bool IsMoving { get; private set; } = false;
    internal bool IsWaitingInLane { get; set; }

    public void SetLaneWaypoints(
        IEnumerable<Vector2> waypoints,
        float laneOffset)   
    {
        var points = new List<Vector2>(waypoints);
        SetWaypoints(CreateLaneWaypoints(points, laneOffset));
    }

    // creates a list of waypoints that are offset from the center, for visually showing cars in the correct lane
    public static List<Vector2> CreateLaneWaypoints(IReadOnlyList<Vector2> points, float laneOffset)
    {
        var offsetPoints = new List<Vector2>(points.Count);
        if (points.Count < 2)
        {
            offsetPoints.AddRange(points);
            return offsetPoints;
        }

        for (int i = 0; i < points.Count; i++)
        {
            Vector2 tangent;

            if (i == 0)
            {
                tangent = points[1] - points[0];
            }
            else if (i == points.Count - 1)
            {
                tangent = points[i] - points[i - 1];
            }
            else
            {
                Vector2 incoming = (points[i] - points[i - 1]).Normalized();
                Vector2 outgoing = (points[i + 1] - points[i]).Normalized();
                float corner = 1.0f + incoming.Dot(outgoing);
                if (corner > 0.5f)
                {
                    // keep the corner aligned with both lane edges
                    Vector2 turn = (incoming + outgoing) / corner;
                    offsetPoints.Add(points[i] + new Vector2(-turn.Y, turn.X) * laneOffset);
                    continue;
                }
                tangent = points[i + 1] - points[i - 1];
            }

            tangent = tangent.Normalized();

            Vector2 normal = new Vector2(-tangent.Y, tangent.X);
            offsetPoints.Add(points[i] + normal * laneOffset);
        }

        return offsetPoints;
    }   

    

    //set waypoints with default 35
    public void SetWaypoints(IEnumerable<Vector2> waypoints)
    {
        var points = new List<Vector2>(waypoints);

        var speedLimits = new List<float>();

        for (int i = 0; i < points.Count; i++)
        {
            speedLimits.Add(35.0f);
        }

        SetWaypoints(points, speedLimits);
    }

    //set waypoints with speed limit
    public void SetWaypoints(
        IEnumerable<Vector2> waypoints,
        IEnumerable<float> speedLimits,
        bool backOut = false,
        int parkingDrivewayWaypoint = -1)
    {
        _waypoints.Clear();
        _waypoints.AddRange(waypoints);
        _backOut = backOut;
        _parkingDrivewayWaypoint = parkingDrivewayWaypoint;
        _parkingDestination = null;

        //reset travel time when new route
        if (!backOut)
        {
            TravelTimeSeconds = 0;
            IdealTravelTimeSeconds = 0;
            CongestionTimeSeconds = 0;
            ControlWaitTimeSeconds = 0;

            OverlapTimeSeconds = 0;
            OverlapEventCount = 0;

            _overlappingDrivers.Clear();
            _overlappingDriversThisFrame.Clear();
        }

        _waypointSpeedLimits.Clear();
        _waypointSpeedLimits.AddRange(speedLimits);

        while (_waypointSpeedLimits.Count < _waypoints.Count)
        {
            _waypointSpeedLimits.Add(35.0f);
        }

        double routeIdealTime = CalculateIdealTravelTime(_waypoints, _waypointSpeedLimits, reversingSegment: backOut);
        IdealTravelTimeSeconds += routeIdealTime;

        _currentWaypoint = 0;
        IsMoving = _waypoints.Count > 0;

        if (IsMoving)
        {
            // Start at the first point in the route.
            MoveTo(_waypoints[0]);
            _currentWaypoint = 1;
        }
    }

    internal void ContinueWaypoints(IEnumerable<Vector2> waypoints)
    {
        foreach (Vector2 waypoint in waypoints)
        {
            if (_waypoints.Count > 0)
            {
                Vector2 previous = _waypoints[^1];

                float distance = previous.DistanceTo(waypoint);
                float speed = GetSpeedForLimit(35.0f);

                if (speed > 0 )
                {
                    IdealTravelTimeSeconds += distance / speed;
                }
            }
            _waypoints.Add(waypoint);
            _waypointSpeedLimits.Add(35.0f);
        }
        IsMoving = _currentWaypoint < _waypoints.Count;
    }

    internal float GetRemainingRouteDistance() => GetDistanceToWaypoint(_waypoints.Count - 1);

    internal void SetParkingApproach(Structure lot, int firstWaypoint)
    {
        _parkingDestination = lot;
        _parkingApproachStart = firstWaypoint;
        _parkingQueueWaypoint = _waypoints.Count - 1;
    }

    private float GetDistanceToWaypoint(int endWaypoint)
    {
        float distance = 0;
        Vector2 position = GlobalPosition;
        for (int i = _currentWaypoint; i <= endWaypoint; i++)
        {
            distance += position.DistanceTo(_waypoints[i]);
            position = _waypoints[i];
        }
        return distance;
    }

    public void SetTunnelOpenings(Vector2 source, Vector2 sourceDirection, Vector2 consumer, Vector2 consumerDirection)
    {
        _sourceOpening = source;
        _sourceDirection = sourceDirection;
        _hasTunnelOpenings = true;
        _hasLeftTunnel = false;
        _enteringTunnel = false;
        CarGraphics.SetTunnelOpenings(source, sourceDirection, consumer, consumerDirection);
    }

    private void UpdateTunnelClipping()
    {
        if (!_hasTunnelOpenings) return;
        if (!_hasLeftTunnel && (GlobalPosition - _sourceOpening).Dot(_sourceDirection) > CarVisual.HalfLength * GlobalScale.X)
        {
            _hasLeftTunnel = true;
            CarGraphics.FinishLeavingTunnel();
        }
        if (!_enteringTunnel && _currentWaypoint >= _waypoints.Count - 2)
        {
            _enteringTunnel = true;
            CarGraphics.BeginEnteringTunnel();
        }
    }

    
    internal void Advance(double delta)
    {
        // for no route
        if (!IsMoving) return;
        TravelTimeSeconds += delta;
        UpdateOverlapStatistics(delta);
        UpdateTunnelClipping();
        if (_currentWaypoint >= _waypoints.Count)
        {
            CompleteRoute();
            return;
        }

        Vector2 target = _waypoints[_currentWaypoint];
        Vector2 direction = target - GlobalPosition;

        if (direction.Length() < 1.0f)
        {
            MoveTo(target);
            _currentWaypoint++;
            UpdateTunnelClipping();

            if (_currentWaypoint >= _waypoints.Count)
            {
                CompleteRoute();
            }

            return;
        }

        // face forward to route
        bool reversing = _backOut && _currentWaypoint == 1;
        Rotation = (reversing ? -direction : direction).Angle();

        //update speed based on speed limit
        int speedIndex = Mathf.Clamp(_currentWaypoint, 0, _waypointSpeedLimits.Count - 1);

        Speed = GetSpeedForLimit(_waypointSpeedLimits[speedIndex]);

        // stop at signals, then check for other cars
        Vector2 heading = direction.Normalized();
        float stepTime = (float)delta * (reversing ? 0.5f : 1.0f);
        float travel = HeldAtJunction(heading, delta, Speed * stepTime);
        if (travel > 0.0f) travel = Mathf.Min(travel, GetMovementSpeed(heading) * stepTime);

        //check whether normal wait or congestion
        bool normalControlWait = _waitingAt != null && !HasVehicleAhead(heading);

        if (normalControlWait)
        {
            ControlWaitTimeSeconds += delta;
        }

        //only count slowdowns as congestin when not normal waits at junction
        if (!normalControlWait && travel < (Speed - 0.1f) * stepTime)
        {
            CongestionTimeSeconds += delta;
        }
        
        // move to next point with adjusted speed
        MoveTo(GlobalPosition.MoveToward(target, travel));
        UpdateTunnelClipping();

        // check that car made it 
        if (GlobalPosition.DistanceTo(target) < 1.0f)
        {
            MoveTo(target);
            _currentWaypoint++;
            UpdateTunnelClipping();

            if (_currentWaypoint >= _waypoints.Count)
            {
                CompleteRoute();
            }
        }
    }
    
    private void CompleteRoute()
    {
        LeaveJunctionControl();
        IsMoving = false;
        Arrived?.Invoke(this);
    }

    //calculates route with existing LaneGraph
    public bool CalculateRoute(
        LaneGraph laneGraph,
        Func<LaneID, LaneID, float> heuristic = null,
        Func<LaneID, float> laneLength = null)
    {
        Route.Clear();

        if (laneGraph == null || !SourceLane.HasValue || !DestinationLane.HasValue)
        {
            return false;
        }

        LaneID source = SourceLane.Value;
        LaneID destination = DestinationLane.Value;

        //TODO: update the heuristic once lane positions are implemented
        //kinda like djikstra's right now
        heuristic ??= (from, to) => 0.0f;

        var openSet = new PriorityQueue<LaneID, float>();
        var cameFrom = new Dictionary<LaneID, LaneID>();
        var gScore = new Dictionary<LaneID, float>();

        gScore[source] = 0.0f;

        openSet.Enqueue(source, heuristic(source, destination));

        while (openSet.Count > 0)
        {
            LaneID current = openSet.Dequeue();

            if (current == destination)
            {
                //rebuild route
                Route.Add(current);

                while (current != source)
                {
                    current = cameFrom[current];
                    Route.Add(current);
                }

                Route.Reverse();
                return true;
            }

            foreach (LaneConnection connection
                in laneGraph.GetOutgoing(current))
            {
                LaneID neighbor = connection.To;

                float tentativeScore = gScore[current] + (laneLength?.Invoke(neighbor) ?? 1.0f);

                if (!gScore.ContainsKey(neighbor) ||
                    tentativeScore < gScore[neighbor])
                {
                    cameFrom[neighbor] = current;
                    gScore[neighbor] = tentativeScore;

                    float priority = tentativeScore
                        + heuristic(neighbor, destination);

                    openSet.Enqueue(neighbor, priority);
                }
            }
        }

        //no route found
        return false;
    }

    // applies car color
    public void UpdateCarAppearance()
    {
        if (CarGraphics != null)
        {
            CarGraphics.SetCarColor(CarColor);
        }
    }
}
