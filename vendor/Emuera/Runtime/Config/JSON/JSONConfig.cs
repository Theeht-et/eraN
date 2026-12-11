//新設したコンフィグ設定のロード、セーブ、公開を担当する。
using System.IO;
using System.Text.Json;


namespace MinorShift.Emuera.Runtime.Config.JSON;
static class JSONConfig
{
	public static JSONConfigData Data;

	const string _configFileName = "setting.json";
	static string ConfigFilePath => Path.Combine(Program.ExeDir, _configFileName);

	public static void Load()
	{
		if (!File.Exists(ConfigFilePath))
		{
			Data = new JSONConfigData();
			return;
		}

		var json = File.ReadAllText(ConfigFilePath);

		Data = JsonSerializer.Deserialize<JSONConfigData>(json);
	}

	public static void Save()
	{
		var json = JsonSerializer.Serialize(Data);
		File.WriteAllText(ConfigFilePath, json);
	}
}
