using Godot;

public partial class DriverPersonalitiesDialog : ConfirmationDialog
{
	private SpinBox _passive;
	private SpinBox _aggressive;
	private Label _normal;

	public override void _Ready()
	{
		_passive = GetNode<SpinBox>("Fields/Percentages/Passive");
		_aggressive = GetNode<SpinBox>("Fields/Percentages/Aggressive");
		_normal = GetNode<Label>("Fields/Percentages/Normal");

		_passive.ValueChanged += _ => UpdateLimits();
		_aggressive.ValueChanged += _ => UpdateLimits();
		Confirmed += Save;
	}

	public void Open()
	{
		// reset limits first so the saved values aren't clamped by old ones
		_passive.MaxValue = 100;
		_aggressive.MaxValue = 100;
		_passive.SetValueNoSignal(DesignSettings.PassiveDriverPercent);
		_aggressive.SetValueNoSignal(DesignSettings.AggressiveDriverPercent);
		UpdateLimits();
		PopupCentered();
	}

	// caps each box so passive + aggressive never passes 100, and shows the remainder as normal
	private void UpdateLimits()
	{
		_passive.MaxValue = 100 - _aggressive.Value;
		_aggressive.MaxValue = 100 - _passive.Value;
		_normal.Text = $"{100 - _passive.Value - _aggressive.Value}%";
	}

	// anything not passive or aggressive is normal, so the total is always 100%
	private void Save()
	{
		DesignSettings.PassiveDriverPercent = (int)_passive.Value;
		DesignSettings.AggressiveDriverPercent = (int)_aggressive.Value;
		Hide();
	}
}
