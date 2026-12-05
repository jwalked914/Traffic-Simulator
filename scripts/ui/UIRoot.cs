using Godot;
using System;
using System.Linq;
using System.Collections.Generic;

public partial class UIRoot : CanvasLayer
{
	[Signal] public delegate void ToolChangedEventHandler(int tool);
	[Export(PropertyHint.File, "*.tscn")]
	public string MainMenuScene { get; set; } = "res://scenes/MainMenu.tscn";
	public ToolType CurrentTool { get; private set; } = ToolType.None;
	public bool IsSimulating => _drivers != null && _drivers.IsRunning;

	private ToolBox _toolBox;
	private InspectorPanel _inspector;
	private StructureGraph _structures;
	private DriverSpawner _drivers;
	private SimClock _clock;
	private SimManagerPanel _simulationPanel;
	private ScenarioManager _scenario;
	private GridView _grid;
	private RoadGraph _roads;
	private PasteController _paste;
	private SettingsPopup settingsWindow;
	private DriverPersonalitiesDialog _driverPersonalities;
	private Button _driversButton;

	private AcceptDialog _resultsDialog;
	private bool _simulationWasRunning;

	private class ScoreRecord
	{
		public string Name {get; set;}
		public double TotalScore { get; set;}
		public string Breakdown { get; set;}
		public ScenarioData DesignSnapshot { get; set;}
	}

	private readonly List<ScoreRecord> _scoreHistory = new();

	private Button _scoresButton;
	private PanelContainer _scoresPanel;
	private VBoxContainer _scoresList;

	private Window _scoreOptionsWindow;
	private ScoreRecord _selectedScore;
	private ConfirmationDialog _confirmRevert;

	// save/load dialogs
	private FileDialog _fileDialog;
	private ConfirmationDialog _confirmDiscard;
	private AcceptDialog _messageDialog;
	private bool _dialogIsSave;
	private Action _pendingAction;

	private const string SaveDir = "user://scenarios";

	// connects inspector actions, simulation controls, and save/load
	public override void _Ready()
	{
		_toolBox = GetNode<ToolBox>("ToolBox");
		_inspector = GetNode<InspectorPanel>("InspectorPanel");
		_structures = GetNode<StructureGraph>("../World/StructureGraph");
		_drivers = GetNode<DriverSpawner>("../World/DriverSpawner");
		_clock = GetNode<SimClock>("../World/SimClock");
		_scenario = GetNode<ScenarioManager>("../World/ScenarioManager");
		_grid = GetNode<GridView>("../World/GridView");
		_simulationPanel = GetNode<SimManagerPanel>("SimManagerPanel");
		_paste = GetNode<PasteController>("../World/PasteController");
		_driverPersonalities = GetNode<DriverPersonalitiesDialog>("DriverPersonalitiesDialog");
		_driversButton = GetNode<Button>("DriversButton");
		_driversButton.Pressed += () => OnSimMenuItemPressed(8); // same as ≡ > Driver Personalities
		_driverPersonalities.VisibilityChanged += RefreshDriversButton; // update the tooltip after the dialog closes
		settingsWindow = new SettingsPopup();
		AddChild(settingsWindow);

		_simulationPanel.ToggleRequested += StartSimulation;
		_simulationPanel.StopRequested += StopSimulation;
		_drivers.StateChanged += RefreshSimulationControls;
		_clock.StateChanged += RefreshSimulationControls;
		_clock.DayEnded += OnDayEnded;

		_roads = GetNode<RoadGraph>("../World/RoadGraph");
		_inspector.SetParkingScale(_roads.CellSize, _roads.RoadWidth);
		//connect road settings to road graph
		_inspector.RoadSettingsChanged += OnRoadSettingsChanged;

		//apply starting speed limit
		_roads.SetSpeedLimit(_inspector.SpeedLimit);

		//connect junction template dropdown to road graph and apply the starting template
		_inspector.JunctionTemplateChanged += _roads.SetJunctionTemplate;
		_roads.SetJunctionTemplate(_inspector.ChosenTemplate);

		//junction tool: picking an intersection shows its signal, the dropdown edits it
		_roads.JunctionSelectionChanged += OnJunctionSelected;
		_roads.SignalChanged += OnSignalChanged;
		_inspector.SignalTypeChanged += OnSignalTypeChanged;

		//junction tool: the signal new templates get
		_inspector.PlacementSignalChanged += _roads.SetPlacementSignal;
		_roads.SetPlacementSignal(_inspector.PlacementSignal);
		GetNode<MenuButton>("SimMenuButton").GetPopup().IdPressed += OnSimMenuItemPressed;

		DirAccess.MakeDirRecursiveAbsolute(SaveDir);

		_fileDialog = new FileDialog
		{
			Access = FileDialog.AccessEnum.Userdata,
			Filters = new[] { "*.json ; Traffic scenario" },
			CurrentDir = SaveDir
		};
		_fileDialog.FileSelected += OnFileSelected;
		AddChild(_fileDialog);

		_confirmDiscard = new ConfirmationDialog { DialogText = "Discard unsaved changes?" };
		_confirmDiscard.Confirmed += () => { _pendingAction?.Invoke(); _pendingAction = null; };
		AddChild(_confirmDiscard);

		_messageDialog = new AcceptDialog { Title = "Scenario" };
		AddChild(_messageDialog);

		_resultsDialog = GetNode<AcceptDialog>("ResultsDialog");
		_scoresButton = GetNode<Button>("ScoresButton");
		_scoresPanel = GetNode<PanelContainer>("ScoresPanel");
		_scoresList = GetNode<VBoxContainer>("ScoresPanel/Scroll/ScoresList");
		CreateScoreOptionsWindow();
		_scoresButton.Pressed += () => _scoresPanel.Visible = !_scoresPanel.Visible;
		RefreshScoresMenu();
		UpdateScoreChip();

		_toolBox.ToolSelected += OnToolSelected;
		_inspector.DraftChanged += _structures.SetDraft;
		_inspector.ApplyRequested += ApplyStructure;
		_inspector.DeleteRequested += DeleteStructure;
		_inspector.NewRequested += () => _toolBox.SelectTool(ToolType.Structure);
		_inspector.CloseRequested += () => _toolBox.SelectTool(ToolType.None);
		_structures.SelectionChanged += OnStructureSelected;
		_structures.StructuresChanged += _inspector.RefreshDetails;
		_structures.PlacementRejected += _inspector.SetMessage;

		// load a scenario selected from the main menu, if one was selected
		string path = ScenarioLoadRequest.PendingPath;
		if (!string.IsNullOrEmpty(path))
		{
			ScenarioLoadRequest.PendingPath = null;
			ImportResult result = _scenario.LoadFrom(path);
			_toolBox.SelectTool(ToolType.None);
			ReportErrors(result);
		}

		RefreshSimulationControls();
	}


	private void RefreshScoresMenu()
	{
		foreach (Node child in _scoresList.GetChildren())
		{
			_scoresList.RemoveChild(child);
			child.QueueFree();
		}

		if (_scoreHistory.Count == 0)
		{
			Label emptyLabel = new Label
			{
				Text = "No simulation scores yet.",
				HorizontalAlignment = HorizontalAlignment.Center
			};

			_scoresList.AddChild(emptyLabel);
			return;
		}

		foreach (ScoreRecord record in _scoreHistory)
		{
			Button scoreButton = new Button
			{
				Text = $"{record.Name} - {record.TotalScore:F0}/100",
				CustomMinimumSize = new Vector2(220, 36),
				SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
			};

			ScoreRecord selectedRecord = record;

			scoreButton.Pressed += () =>
			{
				ShowSavedScore(selectedRecord);
			};

			_scoresList.AddChild(scoreButton);
			scoreButton.AddThemeColorOverride("font_color", ScoreColor(record.TotalScore)); // colors history
		}
	}

	// red under 50, yellow 50-79, green 80+
private static Color ScoreColor(double score) =>
	score >= 80 ? new Color(0.45f, 0.85f, 0.45f) :
	score >= 50 ? new Color(0.95f, 0.8f, 0.3f) :
	new Color(0.95f, 0.4f, 0.4f);

// shows the latest score on the chip, or a dash before the first run
private void UpdateScoreChip()
{
	if (_scoreHistory.Count == 0)
	{
		_scoresButton.Text = "— / 100";
		_scoresButton.RemoveThemeColorOverride("font_color");
		_scoresButton.RemoveThemeColorOverride("font_hover_color");
		_scoresButton.RemoveThemeColorOverride("font_pressed_color");
		_scoresButton.RemoveThemeColorOverride("font_focus_color");
		return;
	}

	double score = _scoreHistory[^1].TotalScore;
	Color color = ScoreColor(score);
	_scoresButton.Text = $"{score:F0} / 100";
	_scoresButton.AddThemeColorOverride("font_color", color);
	_scoresButton.AddThemeColorOverride("font_hover_color", color);
	_scoresButton.AddThemeColorOverride("font_pressed_color", color);
	_scoresButton.AddThemeColorOverride("font_focus_color", color);
}

	private void ShowSavedScore (ScoreRecord record)
	{
		_selectedScore = record;
		_scoreOptionsWindow.PopupCentered();
	}

	private void DisplaySavedScore(ScoreRecord record)
	{
		_resultsDialog.Title = record.Name;
		_resultsDialog.DialogText = record.Breakdown;
		_resultsDialog.PopupCentered();	
	}

	// handles all keyboard shortcuts
	public override void _UnhandledKeyInput(InputEvent @event)
	{
		if (@event is not InputEventKey { Pressed: true }) return;
		if (IsSimulating) return; // editing shortcuts are off during a run

		if (@event.IsActionPressed("toggle_erase", false, true)) _toolBox.ToggleErase();
		else if (@event.IsActionPressed("save", false, true)) OnSimMenuItemPressed(1);
		else if (@event.IsActionPressed("copy", false, true)) CopySelection();
		else if (@event.IsActionPressed("paste", false, true)) BeginPaste();
		else if (@event.IsActionPressed("ui_cancel", false, true))
		{
			if (_paste.IsActive) _paste.Cancel();
			else _roads.ClearSelection();
		}
		else if (@event.IsActionPressed("delete_selection", false, true))
		{
			if (_scenario.DeleteSelection(out string error) && error != "")
				_inspector.SetMessage(error);
		}
		else return;

		GetViewport().SetInputAsHandled();
	}

	//gets road settings whenever inspector changes
	private void OnRoadSettingsChanged(int lanesPerDirections, int speedLimit)
	{
		_roads.SetSpeedLimit(speedLimit);
	}

	// disconnects updates when leaving the simulator
	public override void _ExitTree()
	{
		if (_structures == null) return;
		_inspector.RoadSettingsChanged -= OnRoadSettingsChanged;
		_inspector.JunctionTemplateChanged -= _roads.SetJunctionTemplate;
		_roads.JunctionSelectionChanged -= OnJunctionSelected;
		_roads.SignalChanged -= OnSignalChanged;
		_inspector.SignalTypeChanged -= OnSignalTypeChanged;
		_inspector.PlacementSignalChanged -= _roads.SetPlacementSignal;
		_structures.SelectionChanged -= OnStructureSelected;
		_structures.StructuresChanged -= _inspector.RefreshDetails;
		_structures.PlacementRejected -= _inspector.SetMessage;
		_drivers.StateChanged -= RefreshSimulationControls;
		_clock.StateChanged -= RefreshSimulationControls;
		_clock.DayEnded -= OnDayEnded;
		_simulationPanel.ToggleRequested -= StartSimulation;
		_simulationPanel.StopRequested -= StopSimulation;
	}

	// clears the old building selection before switching tools
	private void OnToolSelected(int tool)
	{
		if (IsSimulating && tool != (int)ToolType.None) return;
		CurrentTool = (ToolType)tool;
		_structures.Select(null);
		_inspector.ShowForTool(CurrentTool);
		EmitSignal(SignalName.ToolChanged, tool);
	}

	// shows the picked intersection's signal or returns to the junction tool's settings
	private void OnJunctionSelected(Vector2I? cell)
	{
		if (cell is Vector2I picked)
		{
			_structures.Select(null); // one thing selected at a time
			ShowSelectedJunction(picked);
		}
		else _inspector.ShowForTool(CurrentTool);
	}

	// loads an intersection's signal, shape and sign count into the inspector
	private void ShowSelectedJunction(Vector2I cell) =>
		_inspector.ShowJunction(cell, _roads.GetSignal(cell), _roads.GetConnectionCount(cell), _roads.CountStopSigns(cell));

	// keeps the inspector in step when the selected intersection's signal changes (dropdown or R swap)
	private void OnSignalChanged(Vector2I cell)
	{
		if (_roads.SelectedJunction == cell) ShowSelectedJunction(cell);
	}

	// changes the signal type and keeps the rest of its settings
	private void OnSignalTypeChanged(SignalType type)
	{
		if (_roads.SelectedJunction is not Vector2I cell) return;

		// a new type gets fresh settings (picks the main road for two-way stops)
		SignalSettings current = _roads.GetSignal(cell);
		SignalSettings signal = current.Type == type ? current : _roads.MakeSignal(cell, type);
		// the inspector refreshes through OnSignalChanged
		if (!_roads.SetSignal(cell, signal))
			GD.Print($"Can't set a signal at {cell}: not an intersection");
	}

	// shows the selected building or returns to the active tool's settings
	private void OnStructureSelected(Structure structure)
	{
		if (structure == null) _inspector.ShowForTool(CurrentTool);
		else
		{
			_roads.ClearJunctionSelection(); // one thing selected at a time
			_inspector.ShowStructure(structure);
		}
	}

	// applies the inspector's values or shows why the edit was rejected
	private void ApplyStructure()
	{
		if (!_structures.TryEdit(_structures.Selected, _inspector.ChosenType,
			_inspector.ChosenSize, _inspector.ChosenParkingRows, out string error, _inspector.ChosenDriverCount))
			_inspector.SetMessage(error);
		else _inspector.ShowStructure(_structures.Selected);
	}

	// removes the selected building or shows why it cannot be removed
	private void DeleteStructure()
	{
		if (!_structures.TryRemove(_structures.Selected, out string error))
			_inspector.SetMessage(error);
	}

	private void CopySelection()
	{
		ScenarioData data = _scenario.CaptureSelection();
		if (data == null) return; // keep the user's existing clipboard
        DisplayServer.ClipboardSet(ScenarioSerializer.ToJson(data));
        _roads.ClearSelection();
    }

    private void BeginPaste()
    {
        _toolBox.SelectTool(ToolType.None);   // fires ToolChanged, which cancels any old paste
        ReportErrors(_paste.Begin());
    }

	// starts a run or pauses and resumes the current run
	private void StartSimulation()
	{
		if (!_drivers.IsRunning)
		{
			if (!_drivers.TryStart(_clock.SpawnWindowSeconds, out string error))
			{
				_simulationPanel.SetMessage(error);
				return;
			}
			_clock.Reset();
		}
		_clock.Toggle();
	}

	// clears traffic and returns to build mode
	private void StopSimulation()
	{
		//prevent results popup if simulation didnt fully run because stopper
		_simulationWasRunning = false;

		_drivers.Reset();
		_clock.Reset();
	}

	// updates the controls for the current simulation state
	private void RefreshSimulationControls()
	{
		bool simulationFinished = _simulationWasRunning && !_drivers.IsRunning;
		_simulationWasRunning = _drivers.IsRunning;

		if (!IsSimulating && _clock.Running) _clock.Toggle();
		_drivers.ProcessMode = _clock.Running ? ProcessModeEnum.Inherit : ProcessModeEnum.Disabled;
		_toolBox.SetDisabled(IsSimulating);
		RefreshDriversButton();
		_toolBox.Visible = !IsSimulating;
		_grid.SetEditingEnabled(!IsSimulating);
		if (IsSimulating)
		{
			if (CurrentTool != ToolType.None || _structures.Selected != null)
			{
				_toolBox.SelectTool(ToolType.None);
			}
			_inspector.Hide();
		}
		_simulationPanel.Refresh(IsSimulating, _drivers.SpawnedCount, _drivers.ActiveCount, _drivers.ConsumedCount, _drivers.ReturnedCount);

		if (simulationFinished)
		{
			ShowSimulationResults();
		}
	}

	// greys out the drivers button during a run and shows the current mix in its tooltip
	private void RefreshDriversButton()
	{
		_driversButton.Disabled = IsSimulating;
		_driversButton.TooltipText = IsSimulating
			? "Stop the simulation to change drivers."
			: $"Driver mix\nPassive {DesignSettings.PassiveDriverPercent}%  " +
			  $"Normal {DesignSettings.NormalDriverPercent}%  " +
			  $"Aggressive {DesignSettings.AggressiveDriverPercent}%";
	}

	private void OnSimMenuItemPressed(long id)
	{
		// new, save, save as, and load change the map, so stop the run first
		if (IsSimulating && id <= 3)
		{
			_simulationPanel.SetMessage("Stop the simulation before saving or loading.");
			return;
		}

		switch (id)
		{
			case 0: // new
				RunUnlessDirty(NewScenario);
				break;

			case 1: // save
				if (_scenario.CurrentPath == null) ShowFileDialog(save: true);
				else ReportErrors(_scenario.SaveTo(_scenario.CurrentPath));
				break;

			case 2: // save as
				ShowFileDialog(save: true);
				break;

			case 3: // load
				RunUnlessDirty(() => ShowFileDialog(save: false));
				break;

			case 4: // open save folder
				OS.ShellShowInFileManager(ProjectSettings.GlobalizePath(SaveDir));
				break;

			case 5: // main menu
				GetTree().ChangeSceneToFile(MainMenuScene);
				break;

			case 6: // settings
				settingsWindow.ShowSettings();
				break;

			case 7: // close app
				GetTree().Quit();
				break;

			case 8:
				if (IsSimulating) _simulationPanel.SetMessage("Stop the simulation before changing driver personalities.");
				else _driverPersonalities.Open();
				break;
		}
	}

	private void NewScenario()
	{
		ClearScoreHistory();
		_scenario.NewScenario();
		_toolBox.SelectTool(ToolType.None);
	}

	// asks before throwing away unsaved work
	private void RunUnlessDirty(Action action)
	{
		if (_scenario.IsDirty)
		{
			_pendingAction = action;
			_confirmDiscard.PopupCentered();
		}
		else action();
	}

	private void ShowFileDialog(bool save)
	{
		_dialogIsSave = save;
		_fileDialog.FileMode = save ? FileDialog.FileModeEnum.SaveFile : FileDialog.FileModeEnum.OpenFile;
		_fileDialog.Title = save ? "Save Scenario" : "Load Scenario";
		_fileDialog.PopupCentered(new Vector2I(700, 450));
	}

	private void OnFileSelected(string path)
	{
		if (_dialogIsSave)
		{
			if (!path.EndsWith(".json")) path += ".json";
			ReportErrors(_scenario.SaveTo(path));
			return;
		}

		ImportResult result = _scenario.LoadFrom(path);

		if (result.Success)
		{
			ClearScoreHistory();
		}
		_toolBox.SelectTool(ToolType.None);   // same reset as New
		ReportErrors(result);
	}

	private void ReportErrors(ImportResult result)
	{
		if (result.Success) return;
		_messageDialog.DialogText = string.Join("\n", result.Errors.Take(10));
		_messageDialog.PopupCentered();
	}

	private void CreateScoreOptionsWindow()
	{
    	_scoreOptionsWindow = new Window
    	{
        	Title = "Score Options",
        	Size = new Vector2I(360, 200),
        	Unresizable = true,
        	Visible = false
    	};

    	MarginContainer margin = new MarginContainer
    	{
        	AnchorRight = 1,
        	AnchorBottom = 1,
        	OffsetLeft = 15,
        	OffsetTop = 15,
        	OffsetRight = -15,
        	OffsetBottom = -15
    	};

    	VBoxContainer container = new VBoxContainer
    	{
        	SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        	SizeFlagsVertical = Control.SizeFlags.ExpandFill
    	};

    	container.AddThemeConstantOverride("separation", 10);

    	Button viewButton = new Button
    	{
        	Text = "View full score breakdown",
        	CustomMinimumSize = new Vector2(300, 40),
        	SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
    	};

    	viewButton.Pressed += () =>
    	{
        	_scoreOptionsWindow.Hide();

        	if (_selectedScore != null)
            	DisplaySavedScore(_selectedScore);
    	};

    	Button revertButton = new Button
    	{
        	Text = "Revert to this design",
        	CustomMinimumSize = new Vector2(300, 40),
        	SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
    	};

    	revertButton.Pressed += () =>
    	{
        	_scoreOptionsWindow.Hide();

        	if (_selectedScore != null)
        	{
            	_confirmRevert.DialogText =
                	$"Are you sure you want to replace the current design with {_selectedScore.Name}?";

            	_confirmRevert.PopupCentered();
        	}
    	};

    	Button cancelButton = new Button
    	{
        	Text = "Cancel",
        	CustomMinimumSize = new Vector2(300, 35),
        	SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
    	};

    	cancelButton.Pressed += () => _scoreOptionsWindow.Hide();

    	container.AddChild(viewButton);
    	container.AddChild(revertButton);
    	container.AddChild(cancelButton);

    	margin.AddChild(container);
    	_scoreOptionsWindow.AddChild(margin);

    	_scoreOptionsWindow.CloseRequested += () => _scoreOptionsWindow.Hide();

    	AddChild(_scoreOptionsWindow);

    	_confirmRevert = new ConfirmationDialog
    	{
        	Title = "Confirm Revert",
        	DialogText = "Are you sure you want to replace the current design?"
    	};

    	_confirmRevert.Confirmed += RevertToSelectedScore;

    	AddChild(_confirmRevert);
	}

	private void RevertToSelectedScore()
	{
		if (_selectedScore == null || _selectedScore.DesignSnapshot == null)
		{
			_messageDialog.Title = "Restore Failed";
			_messageDialog.DialogText = "The saved design could not be found.";
			_messageDialog.PopupCentered();
			return;
		}

		ImportResult result = _scenario.Restore(_selectedScore.DesignSnapshot);

		if (!result.Success)
		{
			_messageDialog.Title = "Restore Failed";
			_messageDialog.DialogText = string.Join("\n", result.Errors);
			_messageDialog.PopupCentered();
			return;
		}

		_messageDialog.Title = "Design Restored";
		_messageDialog.DialogText = $"{_selectedScore.Name} has been restored successfully.";
		_messageDialog.PopupCentered();
	}

	private void ShowSimulationResults()
	{
    	string results =
        	$"TOTAL SCORE: {_drivers.TotalScore:F1} / 100\n\n" +

        	$"SCORE BREAKDOWN\n" +
        	$"Travel Time Score: {_drivers.TravelTimeScore:F1} / 25\n" +
        	$"Congestion Score: {_drivers.CongestionScore:F1} / 25\n" +
        	$"Vehicle Collision Score: {_drivers.OverlapScore:F1} / 25\n" +
        	$"Completed Trips Score: {_drivers.CompletionScore:F1} / 25\n\n" +

        	$"SIMULATION STATISTICS\n" +
        	$"Vehicles Spawned: {_drivers.SpawnedCount}\n" +
        	$"Completed Trips: {_drivers.CompletedTripCount}\n" +
			$"Unfinished Trips: {_drivers.UnfinishedTripCount}\n" +
        	$"Average Travel Time: {_drivers.AverageTravelTimeSeconds:F1} seconds\n" +
        	$"Average Congestion: {_drivers.AverageCongestionPercent:F1}%\n" +
        	$"Completion Rate: {_drivers.CompletionRatePercent:F1}%";

		ScoreRecord record = new ScoreRecord
		{
			Name = $"Sim {_scoreHistory.Count + 1}",
			TotalScore = _drivers.TotalScore,
			Breakdown = results,
			DesignSnapshot = _scenario.Capture()
		};

		_scoreHistory.Add(record);
		RefreshScoresMenu();
		UpdateScoreChip();
		_scoresPanel.Visible = false;
		_resultsDialog.Title = record.Name;
    	_resultsDialog.DialogText = record.Breakdown;
    	_resultsDialog.PopupCentered();
	}

	private void ClearScoreHistory()
	{
		_scoreHistory.Clear();
		_scoresPanel.Visible = false;
		RefreshScoresMenu();
		UpdateScoreChip();
	}

	private void OnDayEnded()
	{
		if (_drivers.IsRunning)
		{
			_drivers.FinishSimulation();
		}

		_simulationPanel.SetMessage("Day complete.");
	}
}
