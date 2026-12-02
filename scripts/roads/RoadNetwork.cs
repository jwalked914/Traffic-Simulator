using Godot;
using System.Collections.Generic;
using System;
using System.Linq;

// Owns the road topology and keeps it in sync with LaneGraph
public class RoadNetwork
{
	private readonly List<RoadSegment> _segments = new();
	private readonly Dictionary<Vector2I, RoadJunction> _junctions = new();
	private readonly LaneGraph _laneGraph;

	private const int DefaultLanesPerDirection = 1;

	public IReadOnlyList<RoadSegment> Segments => _segments.AsReadOnly();
	public IReadOnlyDictionary<Vector2I, RoadJunction> Junctions => _junctions;
	public Func<Vector2I, bool> HasExternalAttachmentAt { get; set; }

	// signals are keyed by cell, not stored on RoadJunction,
	// so they survive junctions being rebuilt when roads change
	private readonly Dictionary<Vector2I, SignalSettings> _signals = new();
	public IReadOnlyDictionary<Vector2I, SignalSettings> Signals => _signals;

	public RoadNetwork(LaneGraph laneGraph)
	{
		_laneGraph = laneGraph;
	}

	public RoadJunction GetOrCreateJunction(Vector2I cell)
	{
		if (_junctions.TryGetValue(cell, out RoadJunction existing))
		{
			return existing;
		}

		var junction = new RoadJunction(cell);
		_junctions[cell] = junction;
		return junction;
	}

	public RoadJunction GetJunctionAt(Vector2I cell)
	{
		return _junctions.TryGetValue(cell, out RoadJunction junction) ? junction : null;
	}

	// Creates a segment between two cells, allocates its lanes, and wires those lanes
	// into the junctions at the endpoints.
	public RoadSegment AddSegment(Vector2I a, Vector2I b, float speedLimit = 35.0f)
		{
			return AddSegment(new List<Vector2I> { a, b }, speedLimit);
		}

	public RoadSegment AddSegment(IReadOnlyList<Vector2I> path, float speedLimit = 35.0f, bool allowMerge = true)
	{
		var segment = new RoadSegment(path, speedLimit);
		CreateLanesForSegment(segment);

		RoadJunction junctionA = GetOrCreateJunction(segment.A);
		RoadJunction junctionB = GetOrCreateJunction(segment.B);

		RegisterSegmentLanesAtJunction(segment, junctionA);
		RegisterSegmentLanesAtJunction(segment, junctionB);

		_segments.Add(segment);
		ConnectThroughLanes(junctionA);
		ConnectThroughLanes(junctionB);

		if (allowMerge)
		{
			if (TryMergeAt(segment.A, out RoadSegment mergedA)) return mergedA;
			if (TryMergeAt(segment.B, out RoadSegment mergedB)) return mergedB;
		}

		return segment;
	}

	// splits a dragged path at junctions and skips road sections already occupied
	public List<RoadSegment> AddPath(IReadOnlyList<Vector2I> path, float speedLimit = 35.0f)
	{
		var created = new List<RoadSegment>();
		if (path.Count < 2) return created;

		var seenEdges = new HashSet<(Vector2I, Vector2I)>();
		var connectionsPerCell = new Dictionary<Vector2I, int>();
		var edgeIsNew = new bool[path.Count - 1];
		for (int i = 0; i < edgeIsNew.Length; i++)
		{
			Vector2I from = path[i];
			Vector2I to = path[i + 1];
			bool firstVisit = !seenEdges.Contains((to, from)) && seenEdges.Add((from, to));
			edgeIsNew[i] = firstVisit && !EdgeExists(from, to);
			if (firstVisit)
			{
				connectionsPerCell[from] = connectionsPerCell.GetValueOrDefault(from) + 1;
				connectionsPerCell[to] = connectionsPerCell.GetValueOrDefault(to) + 1;
			}
		}

		for (int i = 0; i < path.Count; i++)
		{
			bool touchesNewEdge = (i > 0 && edgeIsNew[i - 1]) || (i < edgeIsNew.Length && edgeIsNew[i]);
			if (touchesNewEdge) SplitSegmentsAt(path[i]);
		}

		var current = new List<Vector2I> { path[0] };
		for (int i = 0; i < edgeIsNew.Length; i++)
		{
			if (edgeIsNew[i]) current.Add(path[i + 1]);
			bool endPiece = !edgeIsNew[i] || i == edgeIsNew.Length - 1 ||
				IsSegmentEndpoint(path[i + 1]) || path[i + 1] == path[0] ||
				connectionsPerCell[path[i + 1]] > 2;
			if (endPiece)
			{
				if (current.Count > 1) created.Add(AddSegment(current, speedLimit, allowMerge: false));
				current = new List<Vector2I> { path[i + 1] };
			}
		}

		var candidateCells = created
			.SelectMany(s => new[] { s.A, s.B })
			.Distinct()
			.ToList();

		foreach (Vector2I cell in candidateCells)
		{
			TryMergeAt(cell, out _);
		}
		return created.Where(s => _segments.Contains(s)).Distinct().ToList();
	}

	// merge compatible road segments to eliminate false junctions
	public bool TryMergeAt(Vector2I cell, out RoadSegment mergedSegment, bool requireStraight = false)
	{
		mergedSegment = null;
		// check if structure attached
		if (HasExternalAttachmentAt != null && HasExternalAttachmentAt(cell)) return false;

		var incident = _segments.Where(s => s.A == cell || s.B == cell).ToList();
		GD.Print($"TryMergeAt({cell}) incident={incident.Count}");
		if (incident.Count != 2) return false;

		RoadSegment seg1 = incident[0];
		RoadSegment seg2 = incident[1];

		// don't merge closed loops or unequal speed limits
		// closed loops could cause issues with lane graph
		if (seg1 == seg2 || !Godot.Mathf.IsEqualApprox(seg1.SpeedLimit, seg2.SpeedLimit)) return false;

		List<Vector2I> path1 = seg1.B == cell
			? seg1.Path.ToList()
			: Enumerable.Reverse(seg1.Path).ToList();
		List<Vector2I> path2 = seg2.A == cell
			? seg2.Path.ToList()
			: Enumerable.Reverse(seg2.Path).ToList();

		if (path1[0] == path2[^1]) return false;

		if (requireStraight)
		{
			Vector2I dirIn = path1[^1] - path1[^2];
			Vector2I dirOut = path2[1] - path2[0];
			if (dirIn != dirOut) return false;
		}

		// build merged path
		var mergedPath = new List<Vector2I>(path1.Count + path2.Count - 1);
		mergedPath.AddRange(path1);
		mergedPath.AddRange(path2.Skip(1));

		if (mergedPath.Distinct().Count() != mergedPath.Count) return false;

		float speedLimit = seg1.SpeedLimit;

		RemoveSegment(seg1);
		RemoveSegment(seg2);

		_junctions.Remove(cell);

		mergedSegment = AddSegment(mergedPath, speedLimit);
		return true;
	}

	public bool MergeAllRedundantJunctions(bool requireStraight = false)
	{
		bool mergedAny = false;
		foreach (Vector2I cell in _junctions.Keys.ToList())
		{
			if (TryMergeAt(cell, out _, requireStraight))
				mergedAny = true;
		}
		return mergedAny;
	}

	private bool EdgeExists(Vector2I a, Vector2I b)
	{
		foreach (RoadSegment s in _segments)
		{
			for (int i = 1; i < s.Path.Count; i++)
			{
				if ((s.Path[i - 1] == a && s.Path[i] == b) ||
					(s.Path[i - 1] == b && s.Path[i] == a))
				{
					return true;
				}
			}
		}
		return false;
	}


	public void RemoveSegment(RoadSegment segment)
	{
		if (!_segments.Remove(segment))
		{
			return;
		}

		foreach (Lane lane in segment.LanesAtoB.Concat(segment.LanesBtoA))
		{
			_laneGraph.RemoveLane(lane.Id);
		}

		RemoveSegmentLanesFromJunction(segment, segment.A);
		RemoveSegmentLanesFromJunction(segment, segment.B);
	}

	private bool IsSegmentEndpoint(Vector2I cell)
	{
		return _segments.Any(s => s.A == cell || s.B == cell);
	}

	// how many road ends meet at a cell (a loop that starts and ends here counts twice)
	public int GetConnectionCount(Vector2I cell)
	{
		int count = 0;
		foreach (RoadSegment segment in _segments)
		{
			if (segment.A == cell) count++;
			if (segment.B == cell) count++;
		}
		return count;
	}

	// only real intersections (3+ roads) can have signals; bends and dead ends can't
	public bool IsIntersection(Vector2I cell) => GetConnectionCount(cell) >= 3;

	// signal at a cell, or None if it has none or is no longer an intersection
	public SignalSettings GetSignal(Vector2I cell)
	{
		if (!IsIntersection(cell)) return default;
		return _signals.TryGetValue(cell, out SignalSettings signal) ? signal : default;
	}

	// sets or clears a signal; returns false if the cell isn't an intersection
	public bool SetSignal(Vector2I cell, SignalSettings signal)
	{
		if (!IsIntersection(cell)) return false;

		if (signal.Type == SignalType.None) _signals.Remove(cell);
		else _signals[cell] = signal;
		return true;
	}

	private bool SegmentExistsBetween(Vector2I a, Vector2I b)
	{
		return _segments.Any(s => s.Path.Count == 2 &&
			((s.A == a && s.B == b) || (s.A == b && s.B == a)));
	}

	public bool SplitSegmentsAt(Vector2I cell)
	{
		foreach (RoadSegment segment in _segments.ToList())
		{
			int index = -1;
			for (int i = 1; i < segment.Path.Count - 1; ++i)
			{
				if (segment.Path[i] == cell)
				{
					index = i;
					break;
				}
			}
			if (index < 0) continue;

			var first = segment.Path.Take(index + 1).ToList();
			var second = segment.Path.Skip(index).ToList();

			//save speed limit before splitting
			float originalSpeedLimit = segment.SpeedLimit;

			RemoveSegment(segment);

			AddSegment(first, originalSpeedLimit, allowMerge: false);
			AddSegment(second, originalSpeedLimit, allowMerge: false);
			return true;
		}
		return false;
	}

	public void Clear()
	{
		var laneIDs = _segments
			.SelectMany(s => s.LanesAtoB.Concat(s.LanesBtoA))
			.Select(l => l.Id)
			.ToList();

		_laneGraph.RemoveLanes(laneIDs);
		_segments.Clear();
		_junctions.Clear();
		_signals.Clear();
	}

	private void CreateLanesForSegment(RoadSegment segment)
	{
		for (int i = 0; i < DefaultLanesPerDirection; i++)
		{
			LaneID abID = _laneGraph.CreateLaneID();
			segment.LanesAtoB.Add(new Lane(abID, i, LaneType.Driving, segment.SpeedLimit));

			LaneID baID = _laneGraph.CreateLaneID();
			segment.LanesBtoA.Add(new Lane(baID, i, LaneType.Driving, segment.SpeedLimit));
		}
	}

	private void RegisterSegmentLanesAtJunction(RoadSegment segment, RoadJunction junction)
	{
		foreach (Lane lane in segment.LanesAtoB.Concat(segment.LanesBtoA))
		{
			if (!junction.Lanes.Contains(lane))
			{
				junction.Lanes.Add(lane);
			}
		}
	}

	private void RemoveSegmentLanesFromJunction(RoadSegment segment, Vector2I cell)
	{
		RoadJunction junction = GetJunctionAt(cell);

		if (junction == null)
		{
			return;
		}

		foreach (Lane lane in segment.LanesAtoB.Concat(segment.LanesBtoA))
		{
			junction.Lanes.Remove(lane);
		}

		if (junction.Lanes.Count == 0)
		{
			_junctions.Remove(cell);
		}
	}

	private void ConnectThroughLanes(RoadJunction junction)
	{
		var incoming = new List<Lane>();
		var outgoing = new List<Lane>();
		foreach (RoadSegment segment in _segments)
		{
			if (segment.A == junction.AnchorCell)
			{
				incoming.AddRange(segment.LanesBtoA);
				outgoing.AddRange(segment.LanesAtoB);
			}
			if (segment.B == junction.AnchorCell)
			{
				incoming.AddRange(segment.LanesAtoB);
				outgoing.AddRange(segment.LanesBtoA);
			}
		}

		foreach (Lane from in incoming)
		{
			foreach (Lane to in outgoing)
			{
				if (from.Id != to.Id)
				{
					if (!_laneGraph.GetOutgoing(from.Id).Any(connection => connection.To == to.Id))
					{
						_laneGraph.Connect(from.Id, to.Id);
					}
				}
			}
		}
	}
}
