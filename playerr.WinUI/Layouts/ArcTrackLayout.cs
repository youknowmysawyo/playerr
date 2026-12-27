using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using playerr.Animation;
using Windows.Foundation;

namespace playerr.WinUI.Layouts;

/// <summary>
/// Виртуализированная дуговая раскладка.
/// Положение и прозрачность реализованных строк вычисляются композитором
/// из общего ScrollOffset; UI layout обновляется только при изменении
/// диапазона виртуализации.
/// </summary>
public sealed class ArcTrackLayout : VirtualizingLayout
{
    private const double ItemWidth = 470.0;
    private const double ItemHeight = 96.0;
    private const double ThumbnailRadius = 38.0;
    private const double TrackPathRadius = 362.0;

    private const double CenterX = 750.0;
    private const double CenterY = 750.0;
    private const double StartY = 402.0;
    private const double EndY = 1002.0;

    private const double FadeStart = 350.0;
    private const double FadeEnd = 500.0;
    private const double CacheRows = 1.0;

    private double _verticalOffset;
    private int _realizedItemCount;
    private int _realizedFirstIndex = -1;
    private int _realizedLastIndex = -1;

    private Compositor? _compositor;
    private CompositionPropertySet? _motionProperties;

    private readonly ConditionalWeakTable<UIElement, RowAnimationState>
        _rowAnimations = new();

    private sealed class RowAnimationState
    {
        public required ExpressionAnimation Translation { get; init; }
        public required ExpressionAnimation Opacity { get; init; }
        public int ItemIndex { get; set; } = -1;
    }

    public CompositionPropertySet MotionProperties =>
        _motionProperties ??
        throw new InvalidOperationException(
            "Composition layout is not initialized.");

    public void InitializeComposition()
    {
        if (_motionProperties != null)
            return;

        _compositor = CompositionTarget.GetCompositorForCurrentThread();
        _motionProperties = _compositor.CreatePropertySet();
        _motionProperties.InsertScalar("ScrollOffset", (float)_verticalOffset);
        _motionProperties.InsertScalar("SpinAngle", 0.0f);
    }

    public void SetSpinAngle(double angle)
    {
        _motionProperties?.InsertScalar("SpinAngle", (float)angle);
    }

    public double VerticalOffset
    {
        get => _verticalOffset;
        set
        {
            if (!double.IsFinite(value) ||
                Math.Abs(_verticalOffset - value) < 0.000001)
            {
                return;
            }

            _verticalOffset = value;
            _motionProperties?.InsertScalar("ScrollOffset", (float)value);

            if (_realizedItemCount <= 0)
            {
                InvalidateMeasure();
                return;
            }

            GetRealizedRange(
                _realizedItemCount,
                _verticalOffset,
                out int firstIndex,
                out int lastIndex);

            if (firstIndex < 0 || lastIndex < firstIndex)
            {
                if (_realizedFirstIndex >= 0)
                    InvalidateMeasure();

                return;
            }

            // Measure нужен только когда скролл выходит за текущий
            // виртуализированный диапазон. Внутри диапазона Composition
            // перемещает строки без повторных Measure/Arrange.
            if (_realizedFirstIndex < 0 ||
                _realizedLastIndex < 0 ||
                firstIndex < _realizedFirstIndex ||
                lastIndex > _realizedLastIndex)
            {
                InvalidateMeasure();
            }
        }
    }

    public double TrackSpacing => (EndY - StartY) / 6.0;

    public double TrackPathRadiusValue => TrackPathRadius;

    public double GetMaximumOffset(int itemCount)
    {
        return Math.Max(0, (itemCount - 7) * TrackSpacing);
    }

    protected override Size MeasureOverride(
        VirtualizingLayoutContext context,
        Size availableSize)
    {
        _realizedItemCount = context.ItemCount;

        GetRealizedRange(
            _realizedItemCount,
            VerticalOffset,
            out int firstIndex,
            out int lastIndex);

        _realizedFirstIndex = firstIndex;
        _realizedLastIndex = lastIndex;

        if (firstIndex >= 0 && lastIndex >= firstIndex)
        {
            var itemSize = new Size(ItemWidth, ItemHeight);

            for (int index = firstIndex; index <= lastIndex; index++)
            {
                UIElement element = context.GetOrCreateElementAt(index);
                element.Measure(itemSize);
            }
        }

        return new Size(1500.0, 1500.0);
    }

    protected override Size ArrangeOverride(
        VirtualizingLayoutContext context,
        Size finalSize)
    {
        int itemCount = context.ItemCount;

        if (_realizedItemCount != itemCount)
        {
            _realizedItemCount = itemCount;

            GetRealizedRange(
                itemCount,
                VerticalOffset,
                out _realizedFirstIndex,
                out _realizedLastIndex);
        }

        int firstIndex = _realizedFirstIndex;
        int lastIndex = _realizedLastIndex;

        if (firstIndex < 0 || lastIndex < firstIndex)
            return new Size(1500.0, 1500.0);

        for (int index = firstIndex; index <= lastIndex; index++)
        {
            UIElement element = context.GetOrCreateElementAt(index);

            EnsureRowAnimations(element, index);

            // Базовая геометрия постоянна. Translation/Opacity дальше
            // вычисляются на compositor thread из ScrollOffset.
            element.Arrange(new Rect(0, 0, ItemWidth, ItemHeight));
        }

        return new Size(1500.0, 1500.0);
    }

    private void EnsureRowAnimations(UIElement element, int itemIndex)
    {
        if (_compositor == null || _motionProperties == null)
            InitializeComposition();

        if (!_rowAnimations.TryGetValue(element, out RowAnimationState? state))
        {
            string distance = "(402.0 + index * 100.0 - motion.ScrollOffset + 48.0 - 750.0)";
            string absoluteDistance = "Abs(" + distance + ")";

            double joinX = Math.Sqrt(
                TrackPathRadius * TrackPathRadius -
                280.0 * 280.0);

            double continuationCenterX =
                joinX - 1500.0 * joinX / TrackPathRadius;

            double continuationCenterY =
                280.0 - 1500.0 * 280.0 / TrackPathRadius;

            string continuationCenterXText =
                continuationCenterX.ToString("R", CultureInfo.InvariantCulture);

            string continuationCenterYText =
                continuationCenterY.ToString("R", CultureInfo.InvariantCulture);

            string remainingRadiusSquared =
                "(2250000.0 - (" + absoluteDistance + " - " +
                continuationCenterYText + ") * (" +
                absoluteDistance + " - " + continuationCenterYText + "))";

            string horizontalDistance =
                "(" + absoluteDistance + " <= 280.0 ? " +
                "Sqrt(Max(0.0, 131044.0 - " + absoluteDistance +
                " * " + absoluteDistance + ")) : (" +
                remainingRadiusSquared + " <= 0.0 ? " +
                continuationCenterXText + " : " +
                continuationCenterXText + " + Sqrt(" +
                remainingRadiusSquared + ")))";

            string rowDistance = "(" + absoluteDistance + " / 100.0)";
            string transitionProgress =
                "Min(" + rowDistance + " - 1.0, 3.0)";

            string compressedRows =
                "(1.0 + " + transitionProgress +
                " - 0.05 * " + transitionProgress + " * " +
                transitionProgress +
                " + (" + rowDistance + " > 4.0 ? 0.7 * (" +
                rowDistance + " - 4.0) : 0.0))";

            string compressedDistance = "(" + compressedRows + " * 100.0)";

            string visualDistance =
                "(" + absoluteDistance + " <= 100.0 ? " + distance +
                " : (" + distance + " < 0.0 ? -" +
                compressedDistance + " : " + compressedDistance + "))";

            string translationExpression =
                "Vector3(750.0 + " + horizontalDistance +
                " - 38.0 - 42.0, 750.0 + " +
                visualDistance + " - 48.0, 0.0)";

            string fadeProgress =
                "Clamp((" + absoluteDistance + " - 350.0) / 150.0, 0.0, 1.0)";

            string fadeSmooth =
                "(" + fadeProgress + " * " + fadeProgress +
                " * (3.0 - 2.0 * " + fadeProgress + "))";

            string fadeOpacity =
                "(" + absoluteDistance + " <= 350.0 ? 1.0 : (" +
                absoluteDistance + " >= 500.0 ? 0.0 : 1.0 - " +
                fadeSmooth + "))";

            string edgeProgress =
                "Clamp((" + absoluteDistance + " - 220.0) / 80.0, 0.0, 1.0)";

            string edgeSmooth =
                "(" + edgeProgress + " * " + edgeProgress +
                " * (3.0 - 2.0 * " + edgeProgress + "))";

            string opacityExpression =
                fadeOpacity + " * (1.0 - 0.16 * " + edgeSmooth + ")";

            ExpressionAnimation translation =
                _compositor!.CreateExpressionAnimation(translationExpression);

            translation.SetReferenceParameter("motion", _motionProperties!);
            translation.SetScalarParameter("index", (float)itemIndex);
            translation.Target = "Translation";

            ExpressionAnimation opacity =
                _compositor.CreateExpressionAnimation(opacityExpression);

            opacity.SetReferenceParameter("motion", _motionProperties!);
            opacity.SetScalarParameter("index", (float)itemIndex);
            opacity.Target = "Opacity";

            state = new RowAnimationState
            {
                Translation = translation,
                Opacity = opacity,
                ItemIndex = itemIndex
            };

            _rowAnimations.Add(element, state);

            element.StartAnimation(translation);
            element.StartAnimation(opacity);
            return;
        }

        if (state.ItemIndex == itemIndex)
            return;

        state.ItemIndex = itemIndex;
        state.Translation.SetScalarParameter("index", (float)itemIndex);
        state.Opacity.SetScalarParameter("index", (float)itemIndex);
    }

    private void GetRealizedRange(
        int itemCount,
        double verticalOffset,
        out int firstIndex,
        out int lastIndex)
    {
        ArcLayoutMath.GetRealizedRange(
            itemCount,
            StartY,
            EndY,
            CenterY,
            verticalOffset,
            ItemHeight,
            FadeEnd,
            CacheRows,
            out firstIndex,
            out lastIndex);
    }
}
