package com.pcremote.app

import android.content.Context
import android.util.AttributeSet
import android.view.MotionEvent
import android.view.View
import kotlin.math.hypot
import kotlin.math.min

class TouchpadView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null
) : View(context, attrs) {

    var sensitivity: Float = 1.6f
    var onMove: ((Int, Int) -> Unit)? = null
    var onScroll: ((Int, Int) -> Unit)? = null
    var onMouseButton: ((String, String) -> Unit)? = null

    private var p0Id = -1
    private var p0X = 0f
    private var p0Y = 0f
    private var p1Id = -1
    private var p1X = 0f
    private var p1Y = 0f
    private var pointerCountTracked = 0

    private var maxPointers = 0
    private var startTime = 0L
    private var movedDist = 0f
    private var lastTapTime = 0L
    private var isDragging = false

    private var accX = 0f
    private var accY = 0f
    private var scrollAccX = 0f
    private var scrollAccY = 0f

    private fun setPointer(id: Int, x: Float, y: Float) {
        when {
            p0Id == id -> { p0X = x; p0Y = y }
            p1Id == id -> { p1X = x; p1Y = y }
            p0Id == -1 -> { p0Id = id; p0X = x; p0Y = y; pointerCountTracked++ }
            p1Id == -1 -> { p1Id = id; p1X = x; p1Y = y; pointerCountTracked++ }
        }
    }

    private fun removePointer(id: Int) {
        if (p0Id == id) {
            p0Id = -1
            pointerCountTracked--
        } else if (p1Id == id) {
            p1Id = -1
            pointerCountTracked--
        }
    }

    private fun clearPointers() {
        p0Id = -1
        p1Id = -1
        pointerCountTracked = 0
    }

    private fun getXFor(id: Int): Float = when (id) {
        p0Id -> p0X
        p1Id -> p1X
        else -> Float.NaN
    }

    private fun getYFor(id: Int): Float = when (id) {
        p0Id -> p0Y
        p1Id -> p1Y
        else -> Float.NaN
    }

    override fun onTouchEvent(event: MotionEvent): Boolean {
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                requestUnbufferedDispatch(event)
                val now = System.currentTimeMillis()
                clearPointers()
                setPointer(event.getPointerId(0), event.getX(0), event.getY(0))
                maxPointers = 1
                startTime = now
                movedDist = 0f
                accX = 0f
                accY = 0f
                scrollAccX = 0f
                scrollAccY = 0f

                if (now - lastTapTime < 260L) {
                    isDragging = true
                    onMouseButton?.invoke("left", "down")
                }
            }

            MotionEvent.ACTION_POINTER_DOWN -> {
                val idx = event.actionIndex
                setPointer(event.getPointerId(idx), event.getX(idx), event.getY(idx))
                maxPointers = maxOf(maxPointers, event.pointerCount)
            }

            MotionEvent.ACTION_MOVE -> {
                if (event.pointerCount == 1 && pointerCountTracked == 1) {
                    val id = event.getPointerId(0)
                    val px = getXFor(id)
                    val py = getYFor(id)
                    val x = event.getX(0)
                    val y = event.getY(0)
                    if (!px.isNaN()) {
                        val rawDx = x - px
                        val rawDy = y - py
                        val dist = hypot(rawDx, rawDy)
                        movedDist += dist

                        val accel = 1f + min(dist * 0.018f, 1.15f)
                        accX += rawDx * sensitivity * accel
                        accY += rawDy * sensitivity * accel

                        val sx = accX.toInt()
                        val sy = accY.toInt()
                        if (sx != 0 || sy != 0) {
                            accX -= sx
                            accY -= sy
                            onMove?.invoke(sx, sy)
                        }
                    }
                    setPointer(id, x, y)
                } else if (event.pointerCount == 2) {
                    var sumDx = 0f
                    var sumDy = 0f
                    var valid = 0
                    for (i in 0 until 2) {
                        val id = event.getPointerId(i)
                        val x = event.getX(i)
                        val y = event.getY(i)
                        val px = getXFor(id)
                        val py = getYFor(id)
                        if (!px.isNaN()) {
                            sumDx += (x - px)
                            sumDy += (y - py)
                            valid++
                        }
                        setPointer(id, x, y)
                    }
                    if (valid == 2) {
                        val dx = sumDx / 2f
                        val dy = sumDy / 2f
                        movedDist += hypot(dx, dy)

                        scrollAccY += dy * 3.5f
                        scrollAccX += -dx * 3.5f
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

            MotionEvent.ACTION_POINTER_UP -> {
                val idx = event.actionIndex
                removePointer(event.getPointerId(idx))
            }

            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                clearPointers()
                val duration = System.currentTimeMillis() - startTime
                if (isDragging) {
                    isDragging = false
                    onMouseButton?.invoke("left", "up")
                } else if (movedDist < 14f && duration < 240L) {
                    if (maxPointers == 1) {
                        onMouseButton?.invoke("left", "click")
                        lastTapTime = System.currentTimeMillis()
                    } else if (maxPointers == 2) {
                        onMouseButton?.invoke("right", "click")
                    }
                }
                maxPointers = 0
            }
        }
        return true
    }
}
