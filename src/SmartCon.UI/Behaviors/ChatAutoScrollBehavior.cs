using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace SmartCon.UI.Behaviors;

/// <summary>
/// Удерживает список сообщений чата прокрученным к актуальному хвосту: появление нового
/// элемента или дозапись потокового текста прокручивает контейнер вниз, если пользователь
/// не открутил историю вверх вручную. Поддерживает как <see cref="ScrollViewer"/>,
/// так и виртуализуемые <see cref="ItemsControl"/> / <see cref="ListBox"/>.
/// </summary>
public static class ChatAutoScrollBehavior
{
    private const double TailTolerance = 2.0;

    /// <summary>
    /// Коллекция сообщений, за изменениями которой следит поведение автопрокрутки.
    /// </summary>
    public static readonly DependencyProperty ItemsSourceProperty =
        DependencyProperty.RegisterAttached(
            "ItemsSource",
            typeof(IEnumerable),
            typeof(ChatAutoScrollBehavior),
            new PropertyMetadata(null, OnItemsSourceChanged));

    private static readonly DependencyProperty CollectionHandlerProperty =
        DependencyProperty.RegisterAttached(
            "CollectionHandler",
            typeof(NotifyCollectionChangedEventHandler),
            typeof(ChatAutoScrollBehavior),
            new PropertyMetadata(null));

    private static readonly DependencyProperty ItemHandlerProperty =
        DependencyProperty.RegisterAttached(
            "ItemHandler",
            typeof(PropertyChangedEventHandler),
            typeof(ChatAutoScrollBehavior),
            new PropertyMetadata(null));

    private static readonly DependencyProperty TrackedItemsProperty =
        DependencyProperty.RegisterAttached(
            "TrackedItems",
            typeof(HashSet<INotifyPropertyChanged>),
            typeof(ChatAutoScrollBehavior),
            new PropertyMetadata(null));

    private static readonly DependencyProperty ScrollScheduledProperty =
        DependencyProperty.RegisterAttached(
            "ScrollScheduled",
            typeof(bool),
            typeof(ChatAutoScrollBehavior),
            new PropertyMetadata(false));

    private static readonly DependencyProperty LoadedHandlerProperty =
        DependencyProperty.RegisterAttached(
            "LoadedHandler",
            typeof(RoutedEventHandler),
            typeof(ChatAutoScrollBehavior),
            new PropertyMetadata(null));

    /// <summary>Назначает коллекцию сообщений для автопрокрутки элемента.</summary>
    public static void SetItemsSource(DependencyObject element, IEnumerable? value) =>
        element.SetValue(ItemsSourceProperty, value);

    /// <summary>Возвращает коллекцию сообщений, привязанную к элементу.</summary>
    public static IEnumerable? GetItemsSource(DependencyObject element) =>
        (IEnumerable?)element.GetValue(ItemsSourceProperty);

    /// <summary>
    /// Переподписывает обработчики коллекции, элементов и события загрузки при смене источника.
    /// </summary>
    private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer && d is not ItemsControl)
            return;

        if (e.OldValue is INotifyCollectionChanged oldSource
            && d.GetValue(CollectionHandlerProperty) is NotifyCollectionChangedEventHandler oldHandler)
        {
            oldSource.CollectionChanged -= oldHandler;
            d.ClearValue(CollectionHandlerProperty);
        }
        DetachLoadedHandler(d);
        DetachItems(d);

        if (e.NewValue is not IEnumerable newSource || e.NewValue is not INotifyCollectionChanged newNotifier)
            return;

        // Инкрементально обновляем подписки только для затронутых элементов (O(1) на Add/Remove),
        // чтобы не делать O(N²) переподписку всего списка на каждый чанк.
        NotifyCollectionChangedEventHandler collectionHandler = (_, args) =>
        {
            ApplyCollectionChange(d, newSource, args);
            // При Reset (загрузка/смена сессии) прокручиваем безусловно; при дозаписи — только если лента уже внизу.
            ScheduleScroll(d, force: args.Action == NotifyCollectionChangedAction.Reset);
        };
        newNotifier.CollectionChanged += collectionHandler;
        d.SetValue(CollectionHandlerProperty, collectionHandler);

        // Элемент модели представления находится в другом модуле без прямой ссылки из UI-библиотеки,
        // поэтому потоковые свойства отслеживаются по именам. Отслеживаем ReasoningDisplayText и
        // ShowReasoningBlock/IsReasoningExpanded, чтобы рост и сворачивание live-размышлений
        // удерживали ленту внизу и не сбивали IsAtTail перед появлением новых карточек тулов.
        PropertyChangedEventHandler itemHandler = (_, args) =>
        {
            if (args.PropertyName is "Text"
                or "ReasoningText"
                or "ReasoningDisplayText"
                or "ShowReasoningBlock"
                or "IsReasoningExpanded")
            {
                ScheduleScroll(d, force: false);
            }
        };
        d.SetValue(ItemHandlerProperty, itemHandler);
        AttachItems(d, newSource);

        // Внутренний ScrollViewer у ListBox появляется только после применения шаблона при Loaded.
        if (d is ItemsControl && d is FrameworkElement fe)
        {
            if (fe.IsLoaded)
            {
                ScheduleScroll(d, force: true);
            }
            else
            {
                RoutedEventHandler? loadedHandler = null;
                loadedHandler = (_, _) =>
                {
                    fe.Loaded -= loadedHandler;
                    d.ClearValue(LoadedHandlerProperty);
                    ScheduleScroll(d, force: true);
                };
                fe.Loaded += loadedHandler;
                d.SetValue(LoadedHandlerProperty, loadedHandler);
            }
        }
    }

    /// <summary>Снимает отложенный обработчик загрузки шаблона, если он был зарегистрирован.</summary>
    private static void DetachLoadedHandler(DependencyObject target)
    {
        if (target is FrameworkElement fe
            && target.GetValue(LoadedHandlerProperty) is RoutedEventHandler oldLoaded)
        {
            fe.Loaded -= oldLoaded;
            target.ClearValue(LoadedHandlerProperty);
        }
    }

    /// <summary>Инкрементально обновляет подписки на PropertyChanged изменённых сообщений.</summary>
    private static void ApplyCollectionChange(
        DependencyObject target,
        IEnumerable source,
        NotifyCollectionChangedEventArgs args)
    {
        if (args.Action == NotifyCollectionChangedAction.Move)
            return;

        if (args.Action == NotifyCollectionChangedAction.Reset)
        {
            AttachItems(target, source);
            return;
        }

        if (target.GetValue(ItemHandlerProperty) is not PropertyChangedEventHandler handler)
            return;

        var tracked = target.GetValue(TrackedItemsProperty) as HashSet<INotifyPropertyChanged>;
        if (tracked is null)
        {
            tracked = new HashSet<INotifyPropertyChanged>();
            target.SetValue(TrackedItemsProperty, tracked);
        }

        if (args.OldItems is not null)
        {
            foreach (var oldItem in args.OldItems)
            {
                if (oldItem is INotifyPropertyChanged notifier && tracked.Remove(notifier))
                    notifier.PropertyChanged -= handler;
            }
        }

        if (args.NewItems is not null)
        {
            foreach (var newItem in args.NewItems)
            {
                if (newItem is INotifyPropertyChanged notifier && tracked.Add(notifier))
                    notifier.PropertyChanged += handler;
            }
        }
    }

    /// <summary>Полностью переподписывает элементы текущей коллекции при инициализации или Reset.</summary>
    private static void AttachItems(DependencyObject target, IEnumerable source)
    {
        DetachItems(target);
        if (target.GetValue(ItemHandlerProperty) is not PropertyChangedEventHandler handler)
            return;

        var tracked = new HashSet<INotifyPropertyChanged>();
        foreach (var item in source)
        {
            if (item is not INotifyPropertyChanged notifier)
                continue;

            if (tracked.Add(notifier))
                notifier.PropertyChanged += handler;
        }
        target.SetValue(TrackedItemsProperty, tracked);
    }

    /// <summary>Отписывает все ранее отслеживаемые сообщения.</summary>
    private static void DetachItems(DependencyObject target)
    {
        if (target.GetValue(TrackedItemsProperty) is not HashSet<INotifyPropertyChanged> tracked)
            return;

        if (target.GetValue(ItemHandlerProperty) is PropertyChangedEventHandler handler)
        {
            foreach (var item in tracked)
                item.PropertyChanged -= handler;
        }
        tracked.Clear();
    }

    /// <summary>Планирует асинхронную прокрутку в конец ленты с приоритетом Background.</summary>
    private static void ScheduleScroll(DependencyObject target, bool force)
    {
        var scrollViewer = ResolveScrollViewer(target);
        if (scrollViewer is null)
            return;

        if (!force && !IsAtTail(scrollViewer))
            return;

        if (target.GetValue(ScrollScheduledProperty) is true)
            return;

        target.SetValue(ScrollScheduledProperty, true);
        target.Dispatcher.BeginInvoke(
            new Action(() =>
            {
                target.ClearValue(ScrollScheduledProperty);
                var currentViewer = ResolveScrollViewer(target);
                currentViewer?.ScrollToEnd();
            }),
            DispatcherPriority.Background);
    }

    /// <summary>Возвращает сам ScrollViewer или находит его внутри визуального дерева ListBox.</summary>
    private static ScrollViewer? ResolveScrollViewer(DependencyObject target) =>
        target as ScrollViewer ?? FindVisualChild<ScrollViewer>(target);

    /// <summary>Рекурсивно ищет первый дочерний элемент заданного типа в визуальном дереве.</summary>
    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;

            var nested = FindVisualChild<T>(child);
            if (nested is not null)
                return nested;
        }

        return null;
    }

    /// <summary>Проверяет, находится ли область прокрутки вблизи нижнего края списка.</summary>
    private static bool IsAtTail(ScrollViewer scrollViewer) =>
        scrollViewer.ScrollableHeight <= 0
        || scrollViewer.VerticalOffset >= scrollViewer.ScrollableHeight - TailTolerance;
}