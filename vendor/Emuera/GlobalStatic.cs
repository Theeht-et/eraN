using MinorShift.Emuera.GameData.Variable;
using MinorShift.Emuera.GameProc;
using MinorShift.Emuera.GameView;
using MinorShift.Emuera.Runtime.Script.Data;
using MinorShift.Emuera.Runtime.Script.Statements;
using MinorShift.Emuera.Runtime.Script.Statements.Variable;
using MinorShift.Emuera.Runtime.Utils;
using System;
using System.Collections.Generic;
using System.Drawing.Text;
using System.Threading;

namespace MinorShift.Emuera;

/* 1756 作成
 * できるだけデータはprivateにして必要なものだけが参照するようにしようという設計だったのは今は昔。
 * 改変のたびにProcess.Instance.XXXなんかがどんどん増えていく。
 * まあ、増えるのは仕方ないと諦める事にして、行儀の悪い参照の仕方をするものたちをせめて一箇所に集めて管理しようという計画である。
 * これからはInstanceを public static に解放することはやめ、ここから参照する。
 * しかし、できるならここからの参照は減らしたい。
 */
internal static class GlobalStatic
{
	internal sealed class ScopeState
	{
		public IConsoleOutput Console;
		public Process Process;
		public GameBase GameBaseData;
		public ConstantData ConstantData;
		public VariableData VariableData;
		public VariableEvaluator VEvaluator;
		public IdentifierDictionary IdentifierDictionary;
		public ExpressionMediator EMediator;
		public LabelDictionary LabelDictionary;

		public readonly Dictionary<string, long> TempDic = new(StringComparer.OrdinalIgnoreCase);
		public bool ForceQuitAndRestart;

		// 延迟初始化：PrivateFontCollection 的构造在非 Windows 上会触发 GDI+ 异常，
		// 而它仅在执行期（字体族枚举）用到，分析路径绝不触达。延迟可保证无头分析在 Linux 安全。
		private PrivateFontCollection _pfc;
		public PrivateFontCollection Pfc => _pfc ??= new();

		public readonly CtrlZ CtrlZ = new();
		public bool ExistPlugin;

#if DEBUG
		public readonly List<FunctionLabelLine> StackList = [];
#endif

		public void Reset()
		{
			Process = null;
			ConstantData = null;
			GameBaseData = null;
			EMediator = null;
			VEvaluator = null;
			VariableData = null;
			Console = null;
			LabelDictionary = null;
			IdentifierDictionary = null;
			TempDic.Clear();
			ForceQuitAndRestart = false;
			ExistPlugin = false;
#if DEBUG
			StackList.Clear();
#endif
		}

		public void DisposeFonts()
		{
			_pfc?.Dispose();
			_pfc = null;
		}
	}

	internal sealed class ScopeHandle : IDisposable
	{
		private readonly ScopeState _state;
		private readonly ScopeState _previous;
		private int _disposed;

		internal ScopeHandle(ScopeState state, ScopeState previous)
		{
			_state = state;
			_previous = previous;
		}

		/// <summary>
		/// 确保在跨线程或跨 ExecutionContext 调用（如 HeadlessRuntimeSession）时，
		/// 当前异步上下文绑定到此会话的 ScopeState。
		/// </summary>
		internal IDisposable Enter()
		{
			var prior = _current.Value;
			if (ReferenceEquals(prior, _state))
				return NoopDisposable.Instance;
			_current.Value = _state;
			return new RestoreContext(prior);
		}

		public void Dispose()
		{
			if (Interlocked.Exchange(ref _disposed, 1) != 0)
				return;
			try
			{
				_state.DisposeFonts();
				_state.Reset();
			}
			finally
			{
				if (ReferenceEquals(_current.Value, _state))
					_current.Value = _previous;
			}
		}

		private sealed class RestoreContext : IDisposable
		{
			private readonly ScopeState _prior;
			private int _restored;

			internal RestoreContext(ScopeState prior) => _prior = prior;

			public void Dispose()
			{
				if (Interlocked.Exchange(ref _restored, 1) != 0)
					return;
				_current.Value = _prior;
			}
		}

		private sealed class NoopDisposable : IDisposable
		{
			internal static readonly NoopDisposable Instance = new();
			public void Dispose() { }
		}
	}

	private static readonly AsyncLocal<ScopeState> _current = new();
	private static readonly ScopeState _fallback = new();

	private static ScopeState Current => _current.Value ?? _fallback;

	internal static bool HasActiveScope => _current.Value != null;

	/// <summary>
	/// 开启一个基于 AsyncLocal 的会话作用域；Dispose 时自动释放字体资源、复位状态并恢复外层上下文。
	/// </summary>
	public static ScopeHandle OpenScope()
	{
		var previous = _current.Value;
		var state = new ScopeState();
		_current.Value = state;
		return new ScopeHandle(state, previous);
	}

	//これは生成される順序で並んでいる。
	//下から上を参照した場合、nullを返されることがある。
	//Config Replace
	//public static MainWindow MainWindow;
	public static IConsoleOutput Console
	{
		get => Current.Console;
		set => Current.Console = value;
	}
	public static Process Process
	{
		get => Current.Process;
		set => Current.Process = value;
	}
	//Config.RenameDic
	public static GameBase GameBaseData
	{
		get => Current.GameBaseData;
		set => Current.GameBaseData = value;
	}
	public static ConstantData ConstantData
	{
		get => Current.ConstantData;
		set => Current.ConstantData = value;
	}
	public static VariableData VariableData
	{
		get => Current.VariableData;
		set => Current.VariableData = value;
	}
	//StrForm
	public static VariableEvaluator VEvaluator
	{
		get => Current.VEvaluator;
		set => Current.VEvaluator = value;
	}
	public static IdentifierDictionary IdentifierDictionary
	{
		get => Current.IdentifierDictionary;
		set => Current.IdentifierDictionary = value;
	}
	public static ExpressionMediator EMediator
	{
		get => Current.EMediator;
		set => Current.EMediator = value;
	}
	//
	public static LabelDictionary LabelDictionary
	{
		get => Current.LabelDictionary;
		set => Current.LabelDictionary = value;
	}

	//ERBloaderに引数解析の結果を渡すための橋渡し変数
	//1756 Processから移動。Program.AnalysisMode用
	public static Dictionary<string, long> tempDic => Current.TempDic;
	#region EE_FORCE_QUIT_AND_RESTART
	public static bool ForceQuitAndRestart
	{
		get => Current.ForceQuitAndRestart;
		set => Current.ForceQuitAndRestart = value;
	}
	#endregion
	#region EE_フォントファイル対応
	public static PrivateFontCollection Pfc => Current.Pfc;
	#endregion

	public static CtrlZ ctrlZ => Current.CtrlZ;
	#region EE_CALLSHARP注意
	public static bool ExistPlugin
	{
		get => Current.ExistPlugin;
		set => Current.ExistPlugin = value;
	}
	#endregion

#if DEBUG
	public static List<FunctionLabelLine> StackList => Current.StackList;
#endif
	public static void Reset()
	{
		Current.Reset();
	}
}
