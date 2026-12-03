using Godot;
using System.Collections.Generic;

internal sealed class DriverTrafficIndex
{
	private const float CellSize = 80.0f;
	private readonly Dictionary<Vector2I, List<Driver>> _cells = new();

	private static Vector2I GetCell(Vector2 position) => new Vector2I(
		Mathf.FloorToInt(position.X / CellSize), Mathf.FloorToInt(position.Y / CellSize));

	public void Add(Driver driver) => AddToCell(driver, GetCell(driver.GlobalPosition));
	public void Remove(Driver driver) => RemoveFromCell(driver, GetCell(driver.GlobalPosition));
	public void Clear() => _cells.Clear();

	// update the index when a car changes cells
	public void Move(Driver driver, Vector2 from, Vector2 to)
	{
		Vector2I oldCell = GetCell(from);
		Vector2I newCell = GetCell(to);
		if (oldCell == newCell) return;
		RemoveFromCell(driver, oldCell);
		AddToCell(driver, newCell);
	}

	public void CollectNearby(Vector2 position, float range, List<Driver> nearby)
	{
		nearby.Clear();
		Vector2 extent = Vector2.One * range;
		Vector2I min = GetCell(position - extent);
		Vector2I max = GetCell(position + extent);
		for (int y = min.Y; y <= max.Y; y++)
		{
			for (int x = min.X; x <= max.X; x++)
			{
				if (_cells.TryGetValue(new Vector2I(x, y), out var drivers)) nearby.AddRange(drivers);
			}
		}
	}

	private void AddToCell(Driver driver, Vector2I cell)
	{
		if (!_cells.TryGetValue(cell, out var drivers))
		{
			drivers = new List<Driver>();
			_cells.Add(cell, drivers);
		}
		drivers.Add(driver);
	}

	private void RemoveFromCell(Driver driver, Vector2I cell)
	{
		if (!_cells.TryGetValue(cell, out var drivers)) return;
		drivers.Remove(driver);
		if (drivers.Count == 0) _cells.Remove(cell);
	}
}
