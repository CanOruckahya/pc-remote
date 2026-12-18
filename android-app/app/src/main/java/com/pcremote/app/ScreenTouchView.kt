package com.pcremote.app

import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.RectF
import android.os.Handler
import android.os.Looper
import android.util.AttributeSet
import android.view.HapticFeedbackConstants
import android.view.MotionEvent
import android.view.View
import kotlin.math.hypot
import kotlin.math.min

class ScreenTouchView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null
) : View(context, attrs) {

    var rightClickMode: Boolean = false
    var onTouchAction: ((Float, Float, String) -> Unit)? = null
    var onAbsMove: ((Float, Float) -> Unit)? = null
    var onScroll: ((Int, Int) -> Unit)? = null
    var onRightClickModeConsumed: (() -> Unit)? = null

    private var frameBitmap: Bitmap? = null
    private val drawRect = RectF()
    private val paint = Paint(Paint.FILTER_BITMAP_FLAG)
    private val handler = Handler(Looper.getMainLooper())

    private var downX = 0f
    private var downY = 0f
    private var downTime = 0L
    private var moved = false
    private var dragStarted = false
    private var longPressTriggered = false
    private var maxPointers = 0

    private var p0Id = -1
    private var p0X = 0f
    private var p0Y = 0f
    private var p1Id = -1
    private var p1X = 0f
    private var p1Y = 0f
    private var scrollAccX = 0f
    private var scrollAccY = 0f

    private val longPressRunnable = Runnable {
        if (!moved && maxPointers == 1 && !dragStarted) {
            longPressTriggered = true
            performHapticFeedback(HapticFeedbackConstants.LONG_PRESS)
            val (nx, ny) = toNormalized(downX, downY)
            onTouchAction?.invoke(nx, ny, "right_click")
        }
    }

    fun updateFrame(bmp: Bitmap) {
        frameBitmap = bmp
        updateDrawRect()
        invalidate()
    }

    fun clearFrame() {
        frameBitmap = null
        drawRect.setEmpty()
        invalidate()
    }

    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
        super.onSizeChanged(w, h, oldw, oldh)
        updateDrawRect()
    }

    private fun updateDrawRect() {
        val bmp = frameBitmap ?: return
        val vw = width.toFloat()
        val vh = height.toFloat()
        if (vw <= 0f || vh <= 0f || bmp.width <= 0 || bmp.height <= 0) return

        val scale = min(vw / bmp.width.toFloat(), vh / bmp.height.toFloat())
        val dw = bmp.width * scale
        val dh = bmp.height * scale
        val left = (vw - dw) / 2f
        val top = (vh - dh) / 2f
        drawRect.set(left, top, left + dw, top + dh)
    }

    private fun toNormalized(x: Float, y: Float): Pair<Float, Float> {
        if (drawRect.width() <= 0f || drawRect.height() <= 0f) return 0.5f to 0.5f
        val nx = ((x - drawRect.left) / drawRect.width()).coerceIn(0f, 1f)
        val ny = ((y - drawRect.top) / drawRect.height()).coerceIn(0f, 1f)
        return nx to ny
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        val bmp = frameBitmap
        if (bmp != null && !bmp.isRecycled) {
            canvas.drawBitmap(bmp, null, drawRect, paint)
        }
    }

    override fun onTouchEvent(event: MotionEvent): Boolean {
        if (frameBitmap == null) return false
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                requestUnbufferedDispatch(event)
                downX = event.getX(0)
                downY = event.getY(0)
                downTime = System.currentTimeMillis()
                moved = false
                dragStarted = false
                longPressTriggered = false
                maxPointers = 1
                scrollAccX = 0f
                scrollAccY = 0f
                p0Id = event.getPointerId(0)
                p0X = downX
                p0Y = downY
                p1Id = -1
                handler.postDelayed(longPressRunnable, 420L)
            }

            MotionEvent.ACTION_POINTER_DOWN -> {
                handler.removeCallbacks(longPressRunnable)
                maxPointers = maxOf(maxPointers, event.pointerCount)
                if (event.pointerCount >= 2) {
                    p1Id = event.getPointerId(1)
                    p1X = event.getX(1)
                    p1Y = event.getY(1)
                }
            }

            MotionEvent.ACTION_MOVE -> {
                if (event.pointerCount == 1 && maxPointers == 1 && !longPressTriggered) {
                    val x = event.getX(0)
                    val y = event.getY(0)
                    if (!moved && hypot(x - downX, y - downY) > 16f) {
                        moved = true
                        handler.removeCallbacks(longPressRunnable)
                        dragStarted = true
                        val (snx, sny) = toNormalized(downX, downY)
                        onTouchAction?.invoke(snx, sny, "down")
                    }
                    if (dragStarted) {
                        val (nx, ny) = toNormalized(x, y)
                        onAbsMove?.invoke(nx, ny)
                    }
                } else if (event.pointerCount == 2) {
                    var sumDx = 0f
                    var sumDy = 0f
                    var valid = 0
                    for (i in 0 until 2) {
                        val id = event.getPointerId(i)
                        val x = event.getX(i)
                        val y = event.getY(i)
                        if (id == p0Id) {
                            sumDx += x - p0X
                            sumDy += y - p0Y
                            p0X = x
                            p0Y = y
                            valid++
                        } else if (id == p1Id) {
                            sumDx += x - p1X
                            sumDy += y - p1Y
                            p1X = x
                            p1Y = y
                            valid++
                        }
                    }
                    if (valid == 2) {
                        scrollAccY += (sumDy / 2f) * 3.5f
                        scrollAccX += -(sumDx / 2f) * 3.5f
                        val sy = scrollAccY.toInt()
                        val sx = scrollAccX.toInt()
                        if (sy != 0 || sx != 0) {
                            scrollAccY -= sy
                            scrollAccX -= sx
                            onScroll?.invoke(sx, sy)
                        }
                    }
                }
            }

            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                handler.removeCallbacks(longPressRunnable)
                val x = event.getX(0)
                val y = event.getY(0)
                val (nx, ny) = toNormalized(x, y)
                if (dragStarted) {
                    onTouchAction?.invoke(nx, ny, "up")
                } else if (!moved && !longPressTriggered && maxPointers == 1 &&
                    System.currentTimeMillis() - downTime < 350L
                ) {
                    if (rightClickMode) {
                        rightClickMode = false
                        onRightClickModeConsumed?.invoke()
                        onTouchAction?.invoke(nx, ny, "right_click")
                    } else {
                        onTouchAction?.invoke(nx, ny, "click")
                    }
                }
                p0Id = -1
                p1Id = -1
                dragStarted = false
            }
        }
        return true
    }
}
