using Godot;
using System.Collections.Generic;
using System.Text.Json;

public class ScenarioData
{
	public int Version {get; set;} = 1;
	public float CellSize {get; set;}
	public float RoadWidth {get; set;}
	public List<RoadData> Roads {get; set;} = new();
	public List<JunctionData> Junctions { get; set; } = new();
	public List <StructureData> Structures {get; set;} = new();
}

public class RoadData
{
	public List<int[]> Path {get; set;} = new();

	///save speedlimit for roads too but old saves default to 35mph
	public float SpeedLimit { get; set; } = 35.0f;
}

public class JunctionData
{
	public Vector2I Cell { get; set; }
	public SignalSettings Signal { get; set; }
}

public class StructureData
{
	public Vector2I Anchor { get; set; }
	public StructureType Type { get; set; }
	public Dictionary<string, JsonElement> Props { get; set; } = new();
}

public class ImportResult
{
	public List<string> Errors {get;} = new();
	public bool Success => Errors.Count == 0;
}
