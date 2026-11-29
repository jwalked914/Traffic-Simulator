using Godot;

public partial class DriverPersonalitiesDialog : ConfirmationDialog
{
	private LineEdit _passive;
	private LineEdit _normal;
	private LineEdit _aggressive;
	private Label _error;

	public override void _Ready()
	{
		_passive = GetNode<LineEdit>("Fields/Percentages/Passive");
		_normal = GetNode<LineEdit>("Fields/Percentages/Normal");
		_aggressive = GetNode<LineEdit>("Fields/Percentages/Aggressive");
		_error = GetNode<Label>("Fields/Error");
		Confirmed += Save;
	}

	public void Open()
	{
		_passive.Text = DesignSettings.PassiveDriverPercent.ToString();
		_normal.Text = DesignSettings.NormalDriverPercent.ToString();
		_aggressive.Text = DesignSettings.AggressiveDriverPercent.ToString();
		_error.Hide();
		PopupCentered();
	}

	private void Save()
	{
		if (!TryReadPercent(_passive, out int passive) ||
			!TryReadPercent(_normal, out int normal) ||
			!TryReadPercent(_aggressive, out int aggressive))
		{
			_error.Text = "Enter whole percentages from 0 to 100.";
			_error.Show();
			return;
		}

		if (passive + normal + aggressive > 100)
		{
			_error.Text = "The total is over 100%.\nReduce one or more percentages.";
			_error.Show();
			return;
		}

		// any percentage left over gets allocated to normal drivers to ensure that all percents always add up to 100%
		DesignSettings.PassiveDriverPercent = passive;
		DesignSettings.AggressiveDriverPercent = aggressive;
		_normal.Text = DesignSettings.NormalDriverPercent.ToString();
		Hide();
	}

	private static bool TryReadPercent(LineEdit field, out int percent)
	{
		percent = 0;
		return string.IsNullOrWhiteSpace(field.Text) ||
			(int.TryParse(field.Text, out percent) && percent >= 0 && percent <= 100);
	}
}
